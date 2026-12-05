namespace Ubp.Core.Models;

/// <summary>طرق حساب الضريبة في معاملة ضريبية (لا تُزرع قيمها — يعرّفها المستخدم).</summary>
public static class PayrollTaxTreatmentMethods
{
    /// <summary>شرائح المادة 8 من السياسة الضريبية المرتبطة بالمعاملة.</summary>
    public const string Brackets = "BRACKETS";
    /// <summary>نسبة موحدة على الوعاء (تُدخل في المعاملة).</summary>
    public const string Flat = "FLAT";
    /// <summary>معفى من الضريبة تماماً.</summary>
    public const string Exempt = "EXEMPT";
    /// <summary>10% تحت الحساب (ليست قطعية — تُسوَّى عند جهة العمل الأصلية).</summary>
    public const string Flat10OnAccount = "FLAT_10_ON_ACCOUNT";

    public static bool IsValid(string? value) => value is Brackets or Flat or Exempt or Flat10OnAccount;
}

/// <summary>
/// معاملة ضريبية (payroll_tax_treatments): تصنيف الموظف ضريبياً — ليست الشريحة.
/// تربط الموظف بسياسة ضريبية (طريقة الشرائح) أو بطريقة حساب بديلة.
/// كل الحقول يدخلها المستخدم من الشاشة؛ لا توجد معاملات مكوّدة ولا بذرة.
/// </summary>
public sealed class PayrollTaxTreatment
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public string CalculationMethod { get; set; } = PayrollTaxTreatmentMethods.Brackets;
    /// <summary>كود السياسة الضريبية — إلزامي عند طريقة الشرائح فقط.</summary>
    public string? TaxPolicyCode { get; set; }
    /// <summary>النسبة الموحدة — إلزامية عند FLAT؛ اختيارية عند FLAT_10 (الافتراضي 10%).</summary>
    public decimal? FlatRate { get; set; }
    public bool PersonalExemptionEligible { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public string? Notes { get; set; }
    public int Version { get; set; }
}

/// <summary>
/// حالة تأمينية (payroll_insurance_statuses): مؤمّن/غير مؤمّن — تحدد خضوع الموظف
/// للتأمين الصحي الشامل. كل الحقول يدخلها المستخدم من الشاشة؛ لا بذرة.
/// </summary>
public sealed class PayrollInsuranceStatus
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public bool IsInsured { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Notes { get; set; }
    public int Version { get; set; }
}

/// <summary>
/// حالة التأمين الصحي الشامل (payroll_comprehensive_health_statuses): خضوع الموظف
/// للتأمين الصحي الشامل + كود قاعدة التأمين الصحي الشامل المرتبطة (اختياري — بلا
/// كود تُستخدم قاعدة التاريخ السارية كما قبل). كل الحقول يدخلها المستخدم من الشاشة؛ لا بذرة.
/// </summary>
public sealed class PayrollComprehensiveHealthStatus
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    /// <summary>خاضع للتأمين الصحي الشامل — false تعني: لا خصم تأمين صحي شامل من الموظف.</summary>
    public bool IsSubject { get; set; }
    /// <summary>كود قاعدة التأمين الصحي الشامل (payroll_health_insurance_rules) — null تعني قاعدة التاريخ.</summary>
    public string? HealthRuleCode { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Notes { get; set; }
    public int Version { get; set; }
}

/// <summary>أكواد الجنسية المعتمدة في شاشة الموظفين (مصري/غير مصري) — يقرأ المحرك EG فقط.</summary>
public static class PayrollNationalityCodes
{
    public const string Egyptian = "EG";
    public const string NonEgyptian = "NON_EG";

    public static bool IsValid(string? value) => value is Egyptian or NonEgyptian;
}
