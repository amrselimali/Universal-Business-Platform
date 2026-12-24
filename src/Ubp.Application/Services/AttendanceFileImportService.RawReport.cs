using System.Globalization;
using System.Text.RegularExpressions;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

// ===========================================================================
// تقرير البصمة الخام (Standard Report من ماكينات البصمة) — تحويل تلقائي.
// ---------------------------------------------------------------------------
// شكل التقرير: صفوف علوية (عنوان «Attendance Record Report» وفترة التقرير
// من/إلى) يتجاوزها النظام بلا حذف، ثم صف أرقام أيام الشهر (24..30،1..23)،
// ثم كتلة لكل موظف: صف «ID: <الكود> Name: ... Dept.: ...» وصف/صفوف بعده
// فيها أوقات البصمات تحت عمود كل يوم، وقد تأتي الأوقات ملزوقة بلا فاصل
// (08:2217:21) فتُفصَل كل HH:mm على حدة. الدخول والخروج لنفس اليوم في نفس
// الخلية: أول بصمة دخول وآخر بصمة خروج، وما بينهما لا يُحتسَب، لأن التقرير
// الخام لا يحمل اتجاهاً. يمر بعدها على نفس المعاينة
// والتنفيذ ومنع التكرار كأي ملف مربوط الأعمدة، وبلا أي ربط أعمدة.
// ===========================================================================

public sealed partial class AttendanceFileImportService
{
    private static readonly Regex DateTokenRegex = new(
        @"\d{4}[-/]\d{1,2}[-/]\d{1,2}|\d{1,2}[-/]\d{1,2}[-/]\d{4}",
        RegexOptions.Compiled);
    // بلا حدود رقمية حول الوقت: الأوقات قد تأتي ملزوقة بلا فاصل (08:2217:21)
    // فيلتقط كل HH:mm تالياً لسابقه مباشرة؛ والتحقق من البقايا في ExtractTimes.
    private static readonly Regex TimeTokenRegex = new(
        @"(\d{1,2}):(\d{2})(?::(\d{2}))?",
        RegexOptions.Compiled);

    /// <summary>
    /// إن كان الملف تقرير بصمة خاماً حوّله واملأ المعاينة وأعد true؛
    /// غير ذلك أعد false ليكمل مسار الترويسة وربط الأعمدة المعتاد.
    /// </summary>
    private static bool TryPreviewRawReport(
        IReadOnlyList<IReadOnlyList<string>> rows, AttendanceFileImportPreview preview)
    {
        var header = FindDayHeaderRow(rows);
        if (header is null) return false;
        var (headerRow, dayColumns) = header.Value;

        // لا بد من كتلة موظف واحدة على الأقل تحت صف الأيام، وإلا فليس تقريراً خاماً.
        var hasEmployee = false;
        for (var r = headerRow + 1; r < rows.Count && !hasEmployee; r++)
            hasEmployee = EmployeeCodeOf(rows[r]) is not null;
        if (!hasEmployee) return false;

        preview.IsRawReport = true;
        preview.Headers = Array.Empty<string>();

        var period = FindReportPeriod(rows, headerRow);
        if (period is null)
        {
            preview.Errors = new[] { new AttendanceFileImportError
            {
                Row = headerRow + 1,
                Message = "هذا تقرير بصمة خام، لكن فترة التقرير (من تاريخ إلى تاريخ) غير موجودة في الصفوف العلوية، فلا يمكن تحديد شهر كل عمود يوم."
            } };
            return true;
        }
        var (start, _) = period.Value;

        // تاريخ كل عمود يوم: من بداية الفترة بالتسلسل، مع تحقق رقم اليوم.
        var columnDates = new Dictionary<int, DateOnly>();
        var errors = new List<AttendanceFileImportError>();
        for (var i = 0; i < dayColumns.Count; i++)
        {
            var date = start.AddDays(i);
            if (date.Day != dayColumns[i].Day)
            {
                errors.Add(new AttendanceFileImportError
                {
                    Row = headerRow + 1,
                    Message = $"عمود اليوم {dayColumns[i].Day} لا يطابق فترة التقرير التي تبدأ {start:yyyy-MM-dd}."
                });
                continue;
            }
            columnDates[dayColumns[i].Column] = date;
        }
        if (errors.Count > 0)
        {
            preview.Errors = errors;
            return true;
        }

        var events = new List<CanonicalAttendanceEvent>();
        string? currentCode = null;
        // بصمات اليوم الواحد تُجمَع أولاً حتى تُرتَّب ويؤخذ أولها وآخرها.
        var dayPunches = new Dictionary<(string Code, DateOnly Date), List<TimeOnly>>();

        for (var r = headerRow + 1; r < rows.Count; r++)
        {
            var code = EmployeeCodeOf(rows[r]);
            if (code is not null)
            {
                currentCode = code;
                continue;
            }
            if (currentCode is null) continue;
            foreach (var (column, date) in columnDates)
            {
                if (column >= rows[r].Count) continue;
                var cell = rows[r][column].Trim();
                if (cell.Length == 0) continue;
                var times = ExtractTimes(cell);
                if (times.Count == 0)
                {
                    // علامات غير رقمية (غياب/إجازة) تُتجاوَز؛ رقم بلا وقت صالح خطأ.
                    if (cell.Any(char.IsDigit))
                        errors.Add(new AttendanceFileImportError
                        {
                            Row = r + 1,
                            Message = $"وقت بصمة غير صالح في عمود يوم {date.Day}: '{cell}'."
                        });
                    continue;
                }
                var key = (currentCode, date);
                if (!dayPunches.TryGetValue(key, out var list))
                    dayPunches[key] = list = new List<TimeOnly>();
                list.AddRange(times);
            }
        }

        foreach (var ((code, date), times) in dayPunches
                     .OrderBy(p => p.Key.Date).ThenBy(p => p.Key.Code, StringComparer.Ordinal))
        {
            // الدخول والخروج لنفس اليوم في نفس الخلية: أول بصمة دخول وآخر
            // بصمة خروج، وما بينهما لا يُحتسَب. بصمة واحدة دخول بلا خروج.
            var ordered = times.Distinct().OrderBy(t => t).ToList();
            var kept = ordered.Count == 1
                ? new[] { (ordered[0], "in") }
                : new[] { (ordered[0], "in"), (ordered[^1], "out") };
            foreach (var (time, direction) in kept)
            {
                var naive = date.ToDateTime(time);
                events.Add(new CanonicalAttendanceEvent
                {
                    DeviceEmployeeCode = code,
                    EventTime = new DateTimeOffset(naive, CairoOffset(naive)),
                    Direction = direction
                });
            }
        }

        if (events.Count > MaxRows)
            errors.Add(new AttendanceFileImportError
            {
                Row = 0,
                Message = $"التقرير فيه أكثر من {MaxRows} بصمة."
            });

        preview.TotalRows = events.Count;
        preview.ValidEvents = events;
        preview.Errors = errors;
        return true;
    }

    /// <summary>يجد صف أرقام أيام الشهر في أول صفوف الملف (متجاوزاً صفوف العنوان فوقه).</summary>
    private static (int Row, List<(int Column, int Day)> Columns)? FindDayHeaderRow(
        IReadOnlyList<IReadOnlyList<string>> rows)
    {
        for (var r = 0; r < Math.Min(rows.Count, 15); r++)
        {
            var columns = new List<(int, int)>();
            for (var c = 0; c < rows[r].Count; c++)
            {
                var text = rows[r][c].Trim();
                if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var day)
                    && day is >= 1 and <= 31)
                    columns.Add((c, day));
            }
            if (columns.Count < 20) continue;
            // تسلسل أيام متتالية مع التفاف واحد على الأكثر عند نهاية الشهر.
            var wraps = 0;
            var sequential = true;
            for (var i = 1; i < columns.Count && sequential; i++)
            {
                if (columns[i].Item2 == columns[i - 1].Item2 + 1) continue;
                if (columns[i].Item2 == 1 && columns[i - 1].Item2 >= 28 && ++wraps <= 1) continue;
                sequential = false;
            }
            if (sequential) return (r, columns);
        }
        return null;
    }

    /// <summary>فترة التقرير من الصفوف العلوية فوق صف الأيام (أول تاريخين فيها).</summary>
    private static (DateOnly Start, DateOnly End)? FindReportPeriod(
        IReadOnlyList<IReadOnlyList<string>> rows, int headerRow)
    {
        var dates = new List<DateOnly>();
        for (var r = 0; r < headerRow; r++)
        foreach (var cell in rows[r])
        foreach (Match match in DateTokenRegex.Matches(cell))
        {
            if (TryParseReportDate(match.Value, out var date) && !dates.Contains(date))
                dates.Add(date);
        }
        if (dates.Count == 0) return null;
        dates.Sort();
        return (dates[0], dates[^1]);
    }

    private static bool TryParseReportDate(string text, out DateOnly date)
    {
        string[] formats = { "yyyy-MM-dd", "yyyy/MM/dd", "dd/MM/yyyy", "dd-MM-yyyy" };
        return DateOnly.TryParseExact(text, formats, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date);
    }

    /// <summary>كود الموظف من صف «ID: &lt;الكود&gt; Name: ...» أو null إن لم يكن صف موظف.</summary>
    private static string? EmployeeCodeOf(IReadOnlyList<string> row)
    {
        for (var c = 0; c < row.Count; c++)
        {
            var text = row[c].Trim();
            if (!text.Equals("ID:", StringComparison.OrdinalIgnoreCase)
                && !text.StartsWith("ID:", StringComparison.OrdinalIgnoreCase))
                continue;
            // الكود في نفس الخلية بعد «ID:» أو أول خلية غير فارغة بعدها.
            var inline = text[3..].Trim();
            if (inline.Length > 0) return NormalizeCode(inline);
            for (var next = c + 1; next < row.Count; next++)
            {
                var value = row[next].Trim();
                if (value.Length > 0) return NormalizeCode(value);
            }
            return null;
        }
        return null;
    }

    private static string NormalizeCode(string code)
    {
        code = code.Trim().TrimStart('\'');
        // كود رقمي من خلية Excel قد يأتي «1.0» فيُرجَع «1» كما على الماكينة.
        if (double.TryParse(code, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && number == Math.Truncate(number))
            return ((long)number).ToString(CultureInfo.InvariantCulture);
        return code;
    }

    /// <summary>
    /// كل أوقات البصمة في خلية يوم: قد تحمل أكثر من وقت مفصولاً بمسافة أو
    /// سطر، أو ملزوقة بلا فاصل (08:2217:21 و14:0522:1022:20) فتُفصَل كل
    /// HH:mm على حدة، أو كسر يوم Excel. أي رقم زائد لا يكوّن وقتاً صالحاً
    /// يجعل الخلية كلها غير صالحة (قائمة فارغة فيُبلَّغ عنها خطأً).
    /// </summary>
    private static List<TimeOnly> ExtractTimes(string cell)
    {
        var times = new List<TimeOnly>();
        var matches = TimeTokenRegex.Matches(cell);
        if (matches.Count == 0)
        {
            if (double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction)
                && fraction is > 0 and < 1)
            {
                var span = TimeSpan.FromDays(fraction);
                times.Add(new TimeOnly(span.Hours, span.Minutes, span.Seconds));
            }
            return times;
        }

        var lastEnd = -1;
        var residue = new System.Text.StringBuilder();
        foreach (Match match in matches)
        {
            // رقم ملزوق قبل الوقت لا يسبقه وقت ملزوق به: بقية غير صالحة.
            if (match.Index > 0 && char.IsDigit(cell[match.Index - 1]) && match.Index != lastEnd)
                return new List<TimeOnly>();
            residue.Append(cell, lastEnd < 0 ? 0 : lastEnd,
                match.Index - (lastEnd < 0 ? 0 : lastEnd));
            lastEnd = match.Index + match.Length;

            var hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var minute = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var second = match.Groups[3].Success
                ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
            if (hour > 23 || minute > 59 || second > 59)
                return new List<TimeOnly>();
            times.Add(new TimeOnly(hour, minute, second));
        }
        residue.Append(cell, lastEnd, cell.Length - lastEnd);
        // أي رقم خارج الأوقات الملتقطة (ذيل ناقص أو صيغة تالفة) خطأ لا يُتجاوَز.
        if (residue.ToString().Any(char.IsDigit))
            return new List<TimeOnly>();
        return times;
    }
}
