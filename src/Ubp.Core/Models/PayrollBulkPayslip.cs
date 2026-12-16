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
/// القسيمة، مشتركاً حتى تطابق الجماعية الفردية بالحرف.
/// </summary>
public static class PayrollPayslipGrouping
{
    public static IReadOnlyList<PayrollPayslipRow> Group(
        IReadOnlyList<PayrollPayslipRow> lines,
        IReadOnlyCollection<string>? itemCodes, string? label)
    {
        if (itemCodes is null || itemCodes.Count == 0) return lines;
        var codes = itemCodes.Where(c => !string.IsNullOrWhiteSpace(c))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var grouped = lines.Where(l => codes.Contains(l.ItemCode)).ToList();
        if (grouped.Count == 0) return lines;
        var name = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        var result = new List<PayrollPayslipRow>();
        var placed = false;
        foreach (var line in lines)
        {
            if (codes.Contains(line.ItemCode))
            {
                if (!placed)
                {
                    result.Add(new PayrollPayslipRow
                    {
                        ItemCode = "",
                        ItemNameAr = name,
                        ItemNameEn = name,
                        IsGroup = true,
                        Amount = grouped.Sum(l => l.Amount)
                    });
                    placed = true;
                }
                continue;
            }
            result.Add(line);
        }
        return result;
    }
}
