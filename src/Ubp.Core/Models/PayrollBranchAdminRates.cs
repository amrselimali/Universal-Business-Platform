namespace Ubp.Core.Models;

/// <summary>
/// نسبة الإدارة على تحصيل الفرع (0291): أسماء المتغيرات والصيغة وكود التنبيه
/// في مكان واحد، فلا تُكتب نصاً في أكثر من ملف.
/// </summary>
public static class PayrollBranchAdminFee
{
    /// <summary>متغير نسبة الموظف — صفر لمن لا سجل له في جدول النسب.</summary>
    public const string PercentVariable = "ADMIN_FEE_PERCENT";

    /// <summary>متغير تحصيل الفرع في نافذة الدورة (مزود branch_collection).</summary>
    public const string CollectionVariable = "BRANCH_COLLECTION_TOTAL";

    /// <summary>كود الصيغة الجاهزة: النسبة × التحصيل، وصفر بلا نسبة.</summary>
    public const string FormulaCode = "ADMIN_FEE_F";

    /// <summary>تنبيه شفت مفتوح: المبلغ ناقص ولا يمنع الدورة.</summary>
    public const string OpenShiftIssueCode = "PAYROLL_BRANCH_COLLECTION_OPEN_SHIFT";

    /// <summary>سقف تحذيري لمجموع نسب فرع واحد — تحذير في الشاشة بلا منع (0291).</summary>
    public const decimal WarnAboveTotalPercent = 100m;
}

/// <summary>
/// سطر نسبة إدارة: موظف واحد على فرع واحد بنسبة مئوية. أي عدد من السطور لكل
/// فرع مسموح، وكل سطر يُحسب على كامل التحصيل بلا تقسيم (0291).
/// </summary>
public sealed class PayrollBranchAdminRate
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string EmployeeNameAr { get; set; } = "";
    public Guid BranchId { get; set; }
    public string BranchCode { get; set; } = "";
    public string BranchNameAr { get; set; } = "";
    public decimal Percent { get; set; }
    public bool IsActive { get; set; } = true;
    public DateOnly? EffectiveFrom { get; set; }
}

/// <summary>ملخص نسب فرع واحد لعرض التحذير: العدد والمجموع (0291).</summary>
public sealed record PayrollBranchAdminRateSummary(
    Guid BranchId, int RateCount, decimal TotalPercent)
{
    public bool ExceedsWarningLimit => TotalPercent > PayrollBranchAdminFee.WarnAboveTotalPercent;
}
