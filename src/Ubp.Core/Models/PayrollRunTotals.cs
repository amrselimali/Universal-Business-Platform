namespace Ubp.Core.Models;

/// <summary>إجماليات دورة المرتبات (عرض) — نُقلت إلى Core ليفصل عقد الواجهة عن التخزين.</summary>
public sealed class PayrollRunTotals
{
    public int EmployeeCount { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal DeductionsAmount { get; set; }
    public decimal NetAmount { get; set; }
    public int IssueCount { get; set; }
    public int BlockingIssueCount { get; set; }
    /// <summary>الإجمالي يشمل موظفين محجوبين لا تظهر صفوفهم (0326) — لتنبيه الشاشة.</summary>
    public bool IncludesHiddenEmployees { get; set; }
}

/// <summary>
/// مجاميع الموظفين المحجوبين في سجل دورة (0326): صفوفهم غائبة لكن
/// إجماليات السجل تشملهم مطابقة للصرف الفعلي، فتُمرَّر مجاميعهم
/// مجمّعة بلا أسماء لتُضاف لصف الإجمالي مع تنبيه الشاشة.
/// </summary>
public sealed class PayrollRegisterHiddenTotals
{
    public bool IncludesHiddenEmployees { get; set; }
    public decimal NetAmount { get; set; }
    /// <summary>مجموع كل بند (بقيمته الخام) للموظفين المحجوبين — مفتاحه كود البند.</summary>
    public IReadOnlyDictionary<string, decimal> ItemAmounts { get; set; } =
        new Dictionary<string, decimal>();
}
