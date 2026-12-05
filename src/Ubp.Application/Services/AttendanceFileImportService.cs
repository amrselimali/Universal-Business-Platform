using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

// ===========================================================================
// استيراد حضور من ملف Excel/CSV (0255) — الطريقة الثالثة.
// ---------------------------------------------------------------------------
// المسار: رفع → معاينة (أول 10 صفوف صالحة + أخطاء مرقمة بالسطر) → تنفيذ
// بعد معاينة بلا أخطاء فقط. الربط: أي عمود في الملف → حقل موحد، ويُحفَظ
// كملف تعريف في قاعدة البيانات. التنفيذ يمر عبر نفس خدمة الاستقبال
// (AttendanceIngestService) — نفس منع التكرار والسجل واليوميات raw.
// قراءة XLSX بمكتبة ClosedXML (أُضيفت عبر NuGet 0.105.0 واستُعيدت بنجاح
// على هذا الجهاز)؛ وCSV بمحلل صغير داخلي. قالب الملف يُبنى بالكاتب اليدوي
// القائم XlsxStreamWriter (بلا اعتماديات جديدة).
// ===========================================================================

/// <summary>أسماء الحقول الموحدة القابلة للربط من أعمدة الملف.</summary>
public static class AttendanceFileImportFields
{
    public const string DeviceEmployeeCode = "device_employee_code";
    public const string EventTime = "event_time";
    public const string Direction = "direction";
    public const string DeviceRecordNo = "device_record_no";

    public static readonly IReadOnlyList<string> All = new[]
        { DeviceEmployeeCode, EventTime, Direction, DeviceRecordNo };

    public static readonly IReadOnlyList<string> Required = new[]
        { DeviceEmployeeCode, EventTime, Direction };
}

/// <summary>خطأ في سطر من الملف (رقم السطر كما في الملف، الترويسة = 1).</summary>
public sealed class AttendanceFileImportError
{
    public int Row { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>نتيجة معاينة ملف: صفوف صالحة + أخطاء؛ التنفيذ ممنوع مع أي خطأ.</summary>
public sealed class AttendanceFileImportPreview
{
    public string FileName { get; set; } = "";
    public IReadOnlyList<string> Headers { get; set; } = Array.Empty<string>();
    public int TotalRows { get; set; }
    public IReadOnlyList<CanonicalAttendanceEvent> ValidEvents { get; set; } = Array.Empty<CanonicalAttendanceEvent>();
    public IReadOnlyList<AttendanceFileImportError> Errors { get; set; } = Array.Empty<AttendanceFileImportError>();
    /// <summary>أول 10 أحداث صالحة للعرض.</summary>
    public IReadOnlyList<CanonicalAttendanceEvent> PreviewRows =>
        ValidEvents.Take(10).ToList();
    public bool HasErrors => Errors.Count > 0;
}

public sealed class AttendanceFileImportService
{
    public const int MaxFileBytes = 5_000_000;
    public const int MaxRows = 5000;

    private readonly AttendanceIngestService _ingest;

    public AttendanceFileImportService(AttendanceIngestService ingest) => _ingest = ingest;

    /// <summary>يبني ملف القالب XLSX (ترويسة + صفا مثال) بالكاتب اليدوي القائم.</summary>
    public static async Task<byte[]> BuildTemplateAsync(CancellationToken ct = default)
    {
        await using var output = new MemoryStream();
        await using (var writer = new XlsxStreamWriter(output, new[] { "attendance" }))
        {
            await writer.StartSheetAsync(0, ct);
            await writer.WriteHeaderAsync(AttendanceFileImportFields.All, ct);
            await writer.WriteRowAsync(new[]
            {
                XlsxCell.FromText("EMP-101"),
                XlsxCell.FromText("2026-12-05 08:00"),
                XlsxCell.FromText("in"),
                XlsxCell.FromText("1")
            }, ct);
            await writer.WriteRowAsync(new[]
            {
                XlsxCell.FromText("EMP-101"),
                XlsxCell.FromText("2026-12-05 16:30"),
                XlsxCell.FromText("out"),
                XlsxCell.FromText("2")
            }, ct);
            await writer.EndSheetAsync();
        }
        return output.ToArray();
    }

    /// <summary>يقترح ربطاً تلقائياً: عمود اسمه اسم الحقل نفسه.</summary>
    public static Dictionary<string, string> SuggestMapping(IReadOnlyList<string> headers)
    {
        var mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in AttendanceFileImportFields.All)
        {
            var header = headers.FirstOrDefault(h =>
                h.Equals(field, StringComparison.OrdinalIgnoreCase));
            if (header is not null) mapping[field] = header;
        }
        return mapping;
    }

    /// <summary>يقرأ الملف ويعيد المعاينة بلا أي كتابة في قاعدة البيانات.</summary>
    public async Task<AttendanceFileImportPreview> PreviewAsync(Stream fileStream, string fileName,
        IReadOnlyDictionary<string, string> mapping, CancellationToken ct = default)
    {
        var preview = new AttendanceFileImportPreview { FileName = fileName };
        if (fileStream.Length > MaxFileBytes)
        {
            preview.Errors = new[] { new AttendanceFileImportError
                { Row = 0, Message = "الملف أكبر من الحد المسموح (5MB)." } };
            return preview;
        }

        IReadOnlyList<IReadOnlyList<string>> rows;
        try
        {
            rows = Path.GetExtension(fileName).Equals(".csv", StringComparison.OrdinalIgnoreCase)
                ? ReadCsv(fileStream)
                : await ReadXlsxAsync(fileStream, ct);
        }
        catch (Exception ex)
        {
            preview.Errors = new[] { new AttendanceFileImportError
                { Row = 0, Message = $"تعذّرت قراءة الملف: {ex.Message}" } };
            return preview;
        }

        if (rows.Count == 0)
        {
            preview.Errors = new[] { new AttendanceFileImportError
                { Row = 0, Message = "الملف فارغ — لا توجد ترويسة." } };
            return preview;
        }

        var headers = rows[0].Select(h => h.Trim()).ToList();
        preview.Headers = headers;
        if (headers.Any(string.IsNullOrWhiteSpace) || headers.Count != headers.Distinct(StringComparer.OrdinalIgnoreCase).Count())
        {
            preview.Errors = new[] { new AttendanceFileImportError
                { Row = 1, Message = "ترويسة الملف فيها أعمدة فارغة أو مكررة." } };
            return preview;
        }

        var errors = new List<AttendanceFileImportError>();
        var columnIndex = new Dictionary<string, int>();
        foreach (var field in AttendanceFileImportFields.Required)
        {
            if (!mapping.TryGetValue(field, out var header) || string.IsNullOrWhiteSpace(header))
            {
                errors.Add(new AttendanceFileImportError
                    { Row = 0, Message = $"الحقل المطلوب '{field}' بلا عمود مربوط." });
                continue;
            }
            var idx = headers.FindIndex(h => h.Equals(header.Trim(), StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                errors.Add(new AttendanceFileImportError
                    { Row = 0, Message = $"العمود المربوط '{header}' للحقل '{field}' غير موجود في الملف." });
            else
                columnIndex[field] = idx;
        }
        if (mapping.TryGetValue(AttendanceFileImportFields.DeviceRecordNo, out var recordHeader)
            && !string.IsNullOrWhiteSpace(recordHeader))
        {
            var idx = headers.FindIndex(h => h.Equals(recordHeader.Trim(), StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) columnIndex[AttendanceFileImportFields.DeviceRecordNo] = idx;
        }
        if (errors.Count > 0)
        {
            preview.Errors = errors;
            return preview;
        }

        var dataRows = rows.Skip(1).ToList();
        if (dataRows.Count > MaxRows)
        {
            errors.Add(new AttendanceFileImportError
                { Row = 0, Message = $"الملف فيه أكثر من {MaxRows} صفاً." });
            preview.Errors = errors;
            return preview;
        }

        var events = new List<CanonicalAttendanceEvent>();
        preview.TotalRows = dataRows.Count;
        for (var i = 0; i < dataRows.Count; i++)
        {
            var rowNumber = i + 2; // الترويسة سطر 1
            var cells = dataRows[i];
            if (cells.All(string.IsNullOrWhiteSpace)) continue; // سطر فارغ يُتخطَّى
            string Cell(string field) =>
                columnIndex.TryGetValue(field, out var idx) && idx < cells.Count
                    ? cells[idx].Trim() : "";

            var code = Cell(AttendanceFileImportFields.DeviceEmployeeCode);
            var timeText = Cell(AttendanceFileImportFields.EventTime);
            var directionText = Cell(AttendanceFileImportFields.Direction);
            var recordNo = Cell(AttendanceFileImportFields.DeviceRecordNo);

            if (string.IsNullOrWhiteSpace(code))
            {
                errors.Add(new AttendanceFileImportError { Row = rowNumber, Message = "كود الموظف فارغ." });
                continue;
            }
            if (!TryParseEventTime(timeText, out var eventTime))
            {
                errors.Add(new AttendanceFileImportError
                    { Row = rowNumber, Message = $"وقت الحدث غير صالح: '{timeText}'." });
                continue;
            }
            if (!TryNormalizeDirection(directionText, out var direction))
            {
                errors.Add(new AttendanceFileImportError
                    { Row = rowNumber, Message = $"الاتجاه غير صالح: '{directionText}' (المقبول: in/out أو دخول/خروج)." });
                continue;
            }
            events.Add(new CanonicalAttendanceEvent
            {
                DeviceEmployeeCode = code,
                EventTime = eventTime,
                Direction = direction,
                DeviceRecordNo = string.IsNullOrWhiteSpace(recordNo) ? null : recordNo
            });
        }

        preview.ValidEvents = events;
        preview.Errors = errors;
        return preview;
    }

    /// <summary>ينفّذ معاينة نظيفة فقط — مع أي خطأ يرفض بلا كتابة.</summary>
    public Task<AttendanceIngestResponse> ExecuteAsync(AttendanceDevice device,
        AttendanceFileImportPreview preview, CancellationToken ct = default)
    {
        if (preview.HasErrors)
            throw new InvalidOperationException("لا يمكن التنفيذ: المعاينة فيها أخطاء — صحّح الملف والربط أولاً.");
        if (preview.ValidEvents.Count == 0)
            throw new InvalidOperationException("لا توجد صفوف صالحة للتنفيذ.");
        return _ingest.IngestAsync(device, preview.ValidEvents, ct);
    }

    // -- قراءة الملفات --

    private static async Task<IReadOnlyList<IReadOnlyList<string>>> ReadXlsxAsync(Stream stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var workbook = new XLWorkbook(stream);
        var sheet = workbook.Worksheets.FirstOrDefault()
            ?? throw new InvalidOperationException("ملف Excel بلا أوراق.");
        var used = sheet.RangeUsed();
        if (used is null) return Array.Empty<IReadOnlyList<string>>();
        var rows = new List<IReadOnlyList<string>>();
        var columnCount = used.ColumnCount();
        foreach (var row in used.Rows())
        {
            var cells = new List<string>(columnCount);
            for (var c = 1; c <= columnCount; c++)
            {
                var cell = row.Cell(c);
                cells.Add(CellToString(cell));
            }
            rows.Add(cells);
        }
        return rows;
    }

    private static string CellToString(IXLCell cell)
    {
        if (cell.IsEmpty()) return "";
        return cell.DataType switch
        {
            XLDataType.DateTime => cell.GetDateTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            XLDataType.Number => cell.GetDouble().ToString(CultureInfo.InvariantCulture),
            XLDataType.Boolean => cell.GetBoolean() ? "true" : "false",
            _ => cell.GetString().Trim()
        };
    }

    private static IReadOnlyList<IReadOnlyList<string>> ReadCsv(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var text = reader.ReadToEnd();
        var rows = new List<IReadOnlyList<string>>();
        var current = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else field.Append(ch);
            }
            else if (ch == '"') inQuotes = true;
            else if (ch == ',') { current.Add(field.ToString()); field.Clear(); }
            else if (ch == '\r') { /* يُتجاهَل؛ \n ينهي السطر */ }
            else if (ch == '\n') { current.Add(field.ToString()); field.Clear(); rows.Add(current); current = new List<string>(); }
            else field.Append(ch);
        }
        if (field.Length > 0 || current.Count > 0)
        {
            current.Add(field.ToString());
            rows.Add(current);
        }
        return rows;
    }

    // -- تحويل القيم --

    private static readonly string[] TimeFormats =
    {
        "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm",
        "yyyy/MM/dd HH:mm:ss", "yyyy/MM/dd HH:mm", "dd/MM/yyyy HH:mm:ss", "dd/MM/yyyy HH:mm",
        "dd-MM-yyyy HH:mm", "yyyy-MM-dd", "dd/MM/yyyy"
    };

    internal static bool TryParseEventTime(string text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        // رقم تسلسلي Excel (OADate) كما يأتي من خلية رقمية.
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial)
            && serial is > 20000 and < 80000)
        {
            var naive = DateTime.FromOADate(serial);
            value = new DateTimeOffset(naive, CairoOffset(naive));
            return true;
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var withOffset))
        {
            value = withOffset;
            return true;
        }
        if (DateTime.TryParseExact(text, TimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var parsed))
        {
            value = new DateTimeOffset(parsed, CairoOffset(parsed));
            return true;
        }
        return false;
    }

    private static TimeSpan CairoOffset(DateTime naive)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo").GetUtcOffset(naive);
        }
        catch
        {
            return TimeZoneInfo.Local.GetUtcOffset(naive);
        }
    }

    internal static bool TryNormalizeDirection(string text, out string direction)
    {
        direction = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = text.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "in":
            case "دخول":
                direction = "in";
                return true;
            case "out":
            case "خروج":
                direction = "out";
                return true;
            default:
                return false;
        }
    }
}
