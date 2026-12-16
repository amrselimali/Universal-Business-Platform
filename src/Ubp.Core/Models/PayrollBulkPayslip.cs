namespace Ubp.Core.Models;

/// <summary>
/// قسيمة موظف ضمن الطباعة الجماعية لدورة: صف السجل كما هو بترتيب
/// الكشف (الكود اليدوي) وسطور قسيمته من المصدر الواحد
/// PayrollReportingService.PayslipAsync — أرقامها مطابقة للفردية.
/// </summary>
public sealed class PayrollBulkPayslip
{
    public PayrollRegisterRow Row { get; set; } = new();
    public IReadOnlyList<PayrollPayslipRow> Lines { get; set; } =
        Array.Empty<PayrollPayslipRow>();
}

/// <summary>
/// إيصال صرف صافي موظف في دورة: الصافي من نتيجة الدورة، ودفعاته
/// المسجلة كما هي (طريقة/خزينة/تاريخ/مرجع) — ما لم يُسجَّل بعد
/// يبقى خانة فارغة في المطبوع للكتابة اليدوية، لا يُخترع.
/// </summary>
public sealed class PayrollPaymentReceipt
{
    public PayrollRegisterRow Row { get; set; } = new();
    public IReadOnlyList<PayrollPayment> Payments { get; set; } =
        Array.Empty<PayrollPayment>();
    public decimal PaidTotal => Payments.Sum(p => p.Amount);
    public decimal Remaining => Row.NetAmount - PaidTotal;
}

/// <summary>
/// تجميع بنود مختارة من الشاشة في سطر واحد بالقسيمة عند موضع أول
/// بند مختار، بمجموع مبالغها كما هي معروضة — نفس منطق لوحة
/// القسيمة، مشتركاً حتى تطابق الجماعية الفردية بالحرف. ومن 0310
/// أكثر من سطر تجميع، كل سطر باسمه وبنوده، والبند لا يدخل سطرين.
/// </summary>
public static class PayrollPayslipGrouping
{
    public static IReadOnlyList<PayrollPayslipRow> Group(
        IReadOnlyList<PayrollPayslipRow> lines,
        IReadOnlyCollection<string>? itemCodes, string? label) =>
        Group(lines, itemCodes is { Count: > 0 }
            ? new[]
            {
                new PayrollReportGrouping
                {
                    Name = label ?? "", ItemCodes = itemCodes.ToList()
                }
            }
            : Array.Empty<PayrollReportGrouping>());

    public static IReadOnlyList<PayrollPayslipRow> Group(
        IReadOnlyList<PayrollPayslipRow> lines,
        IReadOnlyList<PayrollReportGrouping>? groups)
    {
        if (groups is null || groups.Count == 0) return lines;
        var owner = new Dictionary<string, PayrollPayslipRow>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var codes = (group.ItemCodes ?? new List<string>())
                .Where(c => !string.IsNullOrWhiteSpace(c) &&
                    !owner.ContainsKey(c.Trim()))
                .Select(c => c.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var grouped = lines.Where(l => codes.Contains(l.ItemCode)).ToList();
            if (grouped.Count == 0) continue;
            var name = string.IsNullOrWhiteSpace(group.Name)
                ? null : group.Name.Trim();
            var row = new PayrollPayslipRow
            {
                ItemCode = "",
                ItemNameAr = name,
                ItemNameEn = name,
                IsGroup = true,
                Amount = grouped.Sum(l => l.Amount),
                GroupedLines = grouped
            };
            foreach (var line in grouped) owner[line.ItemCode] = row;
        }
        if (owner.Count == 0) return lines;
        var result = new List<PayrollPayslipRow>();
        var placed = new HashSet<PayrollPayslipRow>();
        foreach (var line in lines)
        {
            if (owner.TryGetValue(line.ItemCode, out var row))
            {
                if (placed.Add(row)) result.Add(row);
                continue;
            }
            result.Add(line);
        }
        return result;
    }
}
