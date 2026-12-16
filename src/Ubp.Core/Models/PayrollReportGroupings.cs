using System.Text.Json;
using Ubp.Core.Results;

namespace Ubp.Core.Models;

/// <summary>
/// عمود/سطر تجميع يعرّفه المستخدم في تقارير المرتبات (0310): اسم
/// وبنود متعددة تنهار في عمود واحد بسجل المرتبات أو سطر واحد
/// بالقسيمة. يمكن تعريف أكثر من عمود تجميع، والبند الواحد لا
/// يدخل عمودين في نفس الوقت. عرض فقط — لا حساب يتغير.
/// </summary>
public sealed class PayrollReportGrouping
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public List<string> ItemCodes { get; set; } = new();
}

/// <summary>أسطح تقارير المرتبات التي تُحفظ تجميعاتها لكل مستخدم.</summary>
public static class PayrollReportGroupingSurfaces
{
    /// <summary>سجل المرتبات (كشف المرتبات) — أعمدة تجميع.</summary>
    public const string Register = "REGISTER";
    /// <summary>قسيمة المرتب — أسطر تجميع.</summary>
    public const string Payslip = "PAYSLIP";

    public static bool IsValid(string? surface) =>
        surface is Register or Payslip;
}

/// <summary>
/// تنقية تجميعات المستخدم قبل الحفظ/العرض: قصّ الاسم، إزالة تكرار
/// البند داخل العمود، إسقاط الأعمدة بلا بنود، ورفض بند يظهر في
/// عمودين برسالة واضحة (لا ازدواج صامت ولا حذف صامت).
/// </summary>
public static class PayrollReportGroupingRules
{
    public const int MaxGroups = 20;
    public const int MaxItemsPerGroup = 100;
    public const int MaxNameLength = 150;

    public static IReadOnlyList<PayrollReportGrouping> Normalize(
        IEnumerable<PayrollReportGrouping>? groups)
    {
        var result = new List<PayrollReportGrouping>();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups ?? Enumerable.Empty<PayrollReportGrouping>())
        {
            var codes = (group.ItemCodes ?? new List<string>())
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (codes.Count == 0) continue;
            if (codes.Count > MaxItemsPerGroup)
                throw new AppException("payroll.reports.group_too_many_items");
            var name = (group.Name ?? "").Trim();
            if (name.Length > MaxNameLength) name = name[..MaxNameLength];
            foreach (var code in codes)
            {
                if (seen.TryGetValue(code, out var other))
                    throw new AppException("payroll.reports.group_item_duplicate",
                        args: new Dictionary<string, string>
                        {
                            ["item"] = code,
                            ["group"] = string.IsNullOrWhiteSpace(other)
                                ? "—" : other
                        });
                seen[code] = name;
            }
            result.Add(new PayrollReportGrouping
            {
                Id = group.Id, Name = name, ItemCodes = codes
            });
            if (result.Count > MaxGroups)
                throw new AppException("payroll.reports.group_too_many");
        }
        return result;
    }
}

/// <summary>
/// تمرير تجميعات الشاشة الحالية إلى صفحة القسائم الجماعية في رابطها
/// (JSON مضغوط في باراميتر واحد) حتى تطابق المطبوعة ما يراه
/// المستخدم، بأكثر من سطر تجميع. فكّ تالف = بلا تجميع لا خطأ.
/// </summary>
public static class PayrollReportGroupingQuery
{
    private sealed class Entry
    {
        public string N { get; set; } = "";
        public List<string> C { get; set; } = new();
    }

    public static string? Encode(IEnumerable<PayrollReportGrouping>? groups)
    {
        var entries = (groups ?? Enumerable.Empty<PayrollReportGrouping>())
            .Where(g => g.ItemCodes is { Count: > 0 })
            .Select(g => new Entry { N = g.Name ?? "", C = g.ItemCodes })
            .ToList();
        return entries.Count == 0
            ? null
            : Uri.EscapeDataString(JsonSerializer.Serialize(entries));
    }

    public static IReadOnlyList<PayrollReportGrouping> Decode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Array.Empty<PayrollReportGrouping>();
        try
        {
            var entries = JsonSerializer.Deserialize<List<Entry>>(value);
            return (entries ?? new List<Entry>())
                .Select(e => new PayrollReportGrouping
                {
                    Name = e.N ?? "", ItemCodes = e.C ?? new List<string>()
                }).ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<PayrollReportGrouping>();
        }
    }
}
