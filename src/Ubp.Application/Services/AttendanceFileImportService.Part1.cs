using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء من AttendanceFileImportService — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class AttendanceFileImportService
{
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
