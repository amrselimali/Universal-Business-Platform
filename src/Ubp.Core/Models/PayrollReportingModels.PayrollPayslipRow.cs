using Ubp.Core.Models;

namespace Ubp.Core.Models;

public sealed class PayrollPayslipRow
{
    public string ItemCode { get; set; } = "";
    /// <summary>اسم البند بالعربية (0288) — القسيمة بالأسماء لا الأكواد.</summary>
    public string? ItemNameAr { get; set; }
    public string? ItemNameEn { get; set; }
    public Guid? PayrollItemId { get; set; }
    /// <summary>سطر مجمّع لبنود مختارة من الشاشة (0288/0310).</summary>
    public bool IsGroup { get; set; }
    /// <summary>بنود السطر المجمع بقيمها — تفصيله عند الضغط، مجموعها مبلغه.</summary>
    public IReadOnlyList<PayrollPayslipRow> GroupedLines { get; set; } =
        Array.Empty<PayrollPayslipRow>();
    public decimal Amount { get; set; }
    public string? FormulaReference { get; set; }

    /// <summary>الاسم المعروض: اسم البند، والكود فقط إن غاب الاسم.</summary>
    public string DisplayName(bool arabic = true) =>
        (arabic ? ItemNameAr : ItemNameEn ?? ItemNameAr) is { Length: > 0 } name
            ? name
            : ItemCode;
}
