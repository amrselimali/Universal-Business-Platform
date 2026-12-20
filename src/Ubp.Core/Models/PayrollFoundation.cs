namespace Ubp.Core.Models;

public static class PayrollEmployeeStatuses
{
    public const string Draft = "draft";
    public const string Incomplete = "incomplete";
    public const string Approved = "approved";
    public const string Suspended = "suspended";
    public const string Terminated = "terminated";
}

public sealed class PayrollEmployeeProfile
{
    public Guid EmployeeId { get; set; }
    public string Status { get; set; } = PayrollEmployeeStatuses.Draft;
    /// <summary>مجموعة المرتبات الواحدة للموظف (البند 6) — NULL تعني بلا مجموعة.</summary>
    public Guid? PayrollGroupId { get; set; }
    public string? NationalId { get; set; }
    public string? PassportNumber { get; set; }
    public string? InsuranceNumber { get; set; }
    public string? TaxTreatmentCode { get; set; }
    /// <summary>تاريخ سريان المعاملة الضريبية الحالية — يُسجَّل عند تغيير المعاملة.</summary>
    public DateOnly? TaxTreatmentEffectiveFrom { get; set; }
    public string? InsuranceStatusCode { get; set; }
    /// <summary>كود حالة التأمين الصحي الشامل (payroll_comprehensive_health_statuses) — NULL تعني بلا حالة شاملة.</summary>
    public string? ComprehensiveHealthStatusCode { get; set; }
    public string? NationalityCode { get; set; }
    public string? WorkPermitStatus { get; set; }
    public DateOnly? ServiceEndDate { get; set; }
    public int? WorkingHoursPerMonth { get; set; }
    /// <summary>سعر ساعة صريح (0286) — null يعني الاشتقاق القائم من الراتب.</summary>
    public decimal? HourlyRate { get; set; }
    /// <summary>سماح تأخير خاص بالموظف بالدقائق (0286) — null يعني سماح الوردية.</summary>
    public int? LatenessGraceMinutes { get; set; }
    public bool TimeManagementEnabled { get; set; }
    public bool SalarySuspended { get; set; }
    public int NonWorkingWives { get; set; }
    public int Dependents { get; set; }
    public int Version { get; set; }
}

public sealed class PayrollEmployeeProfileInput
{
    public string Status { get; set; } = PayrollEmployeeStatuses.Draft;
    /// <summary>مجموعة المرتبات الواحدة للموظف (البند 6) — NULL تعني بلا مجموعة.</summary>
    public Guid? PayrollGroupId { get; set; }
    public string? NationalId { get; set; }
    public string? PassportNumber { get; set; }
    public string? InsuranceNumber { get; set; }
    public string? TaxTreatmentCode { get; set; }
    public DateOnly? TaxTreatmentEffectiveFrom { get; set; }
    public string? InsuranceStatusCode { get; set; }
    public string? ComprehensiveHealthStatusCode { get; set; }
    public string? NationalityCode { get; set; }
    public string? WorkPermitStatus { get; set; }
    public DateOnly? ServiceEndDate { get; set; }
    public int? WorkingHoursPerMonth { get; set; }
    /// <summary>سعر ساعة صريح (0286) — null يعني الاشتقاق القائم من الراتب.</summary>
    public decimal? HourlyRate { get; set; }
    /// <summary>سماح تأخير خاص بالموظف بالدقائق (0286) — null يعني سماح الوردية.</summary>
    public int? LatenessGraceMinutes { get; set; }
    public bool TimeManagementEnabled { get; set; }
    public bool SalarySuspended { get; set; }
    public int NonWorkingWives { get; set; }
    public int Dependents { get; set; }
    /// <summary>كود يدوي لترتيب الموظف في الكشوف (0289) — يُحفظ على employees
    /// من خدمة ملف المرتبات فقط، فلا يمسحه نسخ الإعدادات.</summary>
    public string? ManualSortCode { get; set; }
}

/// <summary>صف موظف مرتبات: البيانات الأساسية من جدول employees + حالة ملف المرتب والبيانات الموسعة.</summary>
public sealed class PayrollEmployeeProfileRow
{
    public Guid EmployeeId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? Phone { get; set; }
    public DateTime? HireDate { get; set; }
    public Guid? BranchId { get; set; }
    public string? BranchName { get; set; }
    public bool IsActive { get; set; }
    public string Status { get; set; } = "";
    /// <summary>مجموعة المرتبات الواحدة للموظف (البند 6) — NULL تعني بلا مجموعة.</summary>
    public Guid? PayrollGroupId { get; set; }
    /// <summary>اسم مجموعة الموظف للعرض — يُملأ بضم payroll_groups (ليس عموداً).</summary>
    public string? GroupName { get; set; }
    public string? NationalId { get; set; }
    public string? PassportNumber { get; set; }
    public string? InsuranceNumber { get; set; }
    public string? TaxTreatmentCode { get; set; }
    public DateOnly? TaxTreatmentEffectiveFrom { get; set; }
    public string? InsuranceStatusCode { get; set; }
    public string? ComprehensiveHealthStatusCode { get; set; }
    public string? NationalityCode { get; set; }
    public string? WorkPermitStatus { get; set; }
    public DateOnly? ServiceEndDate { get; set; }
    public int? WorkingHoursPerMonth { get; set; }
    /// <summary>سعر ساعة صريح (0286) — null يعني الاشتقاق القائم من الراتب.</summary>
    public decimal? HourlyRate { get; set; }
    /// <summary>سماح تأخير خاص بالموظف بالدقائق (0286) — null يعني سماح الوردية.</summary>
    public int? LatenessGraceMinutes { get; set; }
    public bool TimeManagementEnabled { get; set; }
    public bool SalarySuspended { get; set; }
    public int NonWorkingWives { get; set; }
    public int Dependents { get; set; }
    public int Version { get; set; }
    public bool HasProfile { get; set; }
    /// <summary>كود يدوي لترتيب الموظف في الكشوف (0289) — من employees.</summary>
    public string? ManualSortCode { get; set; }
}

/// <summary>إعداد ظهور/إلزام حقل موظف لكل شركة (يُمنع «مخفي ومطلوب»).</summary>
public sealed class PayrollEmployeeFieldSetting
{
    public Guid Id { get; set; }
    public Guid? CompanyId { get; set; }
    public string FieldCode { get; set; } = "";
    public bool IsVisible { get; set; } = true;
    public bool IsRequired { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    public int Version { get; set; }
}

public sealed class PayrollEmployeeContract
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    public string CurrencyCode { get; set; } = "";
    public decimal GrossSalary { get; set; }
    public decimal? InsurableSalary { get; set; }
    public bool IsApproved { get; set; }
    public int Version { get; set; }
}

public sealed class PayrollCostCenterAllocation
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid? BranchId { get; set; }
    public Guid CostCenterId { get; set; }
    public decimal AllocationPercent { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
}

public sealed class PayrollPaymentSetting
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string PaymentMethodCode { get; set; } = "";
    /// <summary>معرّف طريقة الخزينة (0314): الكود وحده لا يميّز الطرق الافتراضية
    /// المكررة بكود 'DEFAULT' بين الخزائن. null في الصفوف القديمة غير المحددة.</summary>
    public Guid? TreasuryMethodId { get; set; }
    public decimal? Amount { get; set; }
    public decimal? Percentage { get; set; }
    public string? AccountReference { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    /// <summary>اسم الطريقة للعرض فقط (ضم treasury_methods — ليس عموداً).</summary>
    public string? MethodNameAr { get; set; }
    /// <summary>اسم الخزينة للعرض فقط (ضم treasuries — ليس عموداً).</summary>
    public string? TreasuryName { get; set; }
}
