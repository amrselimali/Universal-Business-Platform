namespace Ubp.Core.Models;

/// <summary>طبيعة بند المرتب — 0236.</summary>
public static class PayrollItemNatures
{
    public const string Addition = "addition";
    public const string Deduction = "deduction";
    public static bool IsValid(string? value) => value is Addition or Deduction;
}

/// <summary>بنود الخصم المزروعة التي يُحلّ حسابها حياً من افتراضيات الترحيل
/// عند غياب المخزّن (فخ 0260) — مصدر حقيقة واحد بدل مجموعتين مكررتين
/// يجب أن تبقيا متطابقتين. OVERTIME إضافة لا خصم فلا يدخل هنا.</summary>
public static class PayrollLiveDeductionItemCodes
{
    public static readonly HashSet<string> Codes = new(StringComparer.OrdinalIgnoreCase)
    {
        "LOAN_DEDUCTION", "PENALTY_DEDUCTION", "ABSENCE_DEDUCTION", "EMPLOYEE_SESSION_DEDUCTION"
    };
}

/// <summary>
/// تصنيف بند المرتبات (category_code): قيمتان معروفتان فقط — استحقاق
/// يزيد الإجمالي، وخصم ينقص الصافي. أي قيمة أخرى (من استيراد أو بيانات
/// قديمة) غير معروفة، والحساب القائم يعامل كل ما ليس استحقاقاً خصماً؛
/// لذلك يُنبَّه عليها في ملاحظات الدورة بدل قلب الصافي بصمت.
/// </summary>
public static class PayrollItemCategories
{
    public const string Earning = "earning";
    public const string Deduction = "deduction";

    /// <summary>هل التصنيف معروف للحساب كما هو مكتوب تماماً (بلا تجاهل مسافات)؟</summary>
    public static bool IsKnown(string? category) =>
        string.Equals(category, Earning, StringComparison.OrdinalIgnoreCase)
        || string.Equals(category, Deduction, StringComparison.OrdinalIgnoreCase);
}

public sealed class PayrollItem
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public string CategoryCode { get; set; } = "earning";
    /// <summary>طبيعة البند: addition (إضافة) أو deduction (خصم) — 0236.</summary>
    public string Nature { get; set; } = PayrollItemNatures.Addition;
    /// <summary>الحساب المربوط بالبند في شجرة الحسابات — 0236.</summary>
    public Guid? AccountId { get; set; }
    public string? AccountName { get; set; }
    public bool IsVariable { get; set; }
    public bool AffectsNetSalary { get; set; } = true;
    public bool IsTaxable { get; set; }
    public bool IsInsurable { get; set; }
    public bool EmployerBorne { get; set; }
    public bool AllowNegative { get; set; }
    /// <summary>كود يدوي اختياري لترتيب البند في الأعمدة والكشوف (0293):
    /// تصاعدي، والفارغ بعد المرقّمين، والتكرار مسموح بترتيب ثانوي بالاسم.</summary>
    public int? ManualSortCode { get; set; }
    /// <summary>بند عمولة يتجاهل نسبة ربح الصنف (تُعامَل 100) — عمولة الإيراد المباشر (0302).</summary>
    public bool CommissionIgnoreProfitPercent { get; set; }
    public int Version { get; set; }
}

public sealed class PayrollItemVersion
{
    public Guid Id { get; set; }
    public Guid PayrollItemId { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    public string CalculationType { get; set; } = "manual";
    public string? FormulaCode { get; set; }
    /// <summary>نسبة مئوية (لطريقة percentage فقط — تُملأ من سياسة البند في الذاكرة، لا من قاعدة البيانات).</summary>
    public decimal? Percentage { get; set; }
    /// <summary>أساس النسبة المئوية (CONTRACT_GROSS/GROSS/INSURABLE — من سياسة البند في الذاكرة).</summary>
    public string? PercentageBase { get; set; }
    public decimal? MinimumValue { get; set; }
    public decimal? MaximumValue { get; set; }
    public string RoundingMode { get; set; } = "none";
    public int Version { get; set; }
    public bool IsApproved { get; set; }
}

public sealed class PayrollDataSource
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string ProviderCode { get; set; } = "";
    public string AggregationCode { get; set; } = "sum";
    public bool IncludeCancelled { get; set; }
    public bool IsActive { get; set; } = true;
    public int Version { get; set; }
}

public sealed class PayrollSourceSnapshot
{
    public Guid Id { get; set; }
    public Guid DataSourceId { get; set; }
    public DateTime CutoffAt { get; set; }
    public DateOnly PeriodFrom { get; set; }
    public DateOnly PeriodTo { get; set; }
    /// <summary>مرجع المصدر — معرّف دورة المرتبات التي قرأت المصدر (لإعادة الحساب دون تكرار).</summary>
    public string? SourceReference { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class PayrollSourceAllocation
{
    public Guid Id { get; set; }
    public Guid SourceSnapshotId { get; set; }
    public Guid EmployeeId { get; set; }
    public string AllocationMethod { get; set; } = "direct";
    public decimal SourceValue { get; set; }
    public decimal AllocatedValue { get; set; }
    public decimal? AllocationPercent { get; set; }
    public string? RuleVersion { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>مجموعة مرتبات (payroll_groups): تربط الموظفين بدورة وقواعد وعملة.</summary>
public sealed class PayrollGroup
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public bool IsActive { get; set; } = true;
    public int Version { get; set; }
}

/// <summary>طرق توزيع الحركة المشتركة — نفس الست في قيد CHECK على payroll_source_allocations (0116).</summary>
public static class PayrollDistributionMethods
{
    public const string Direct = "direct";
    public const string Percentage = "percentage";
    public const string Fixed = "fixed";
    public const string Equal = "equal";
    public const string Formula = "formula";
    public const string Ignore = "ignore";
    public static IReadOnlyList<string> All { get; } =
        new[] { Direct, Percentage, Fixed, Equal, Formula, Ignore };
    public static bool IsValid(string? value) => value is not null && All.Contains(value);
}

/// <summary>قاعدة توزيع مخزَّنة (payroll_distribution_rules — 0254): تعريف فقط،
/// لا يقرأها محرك الحساب بعد؛ تطبيقها أثناء الدورة خطوة منفصلة بانتظار القرار.</summary>
public sealed class PayrollDistributionRule
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    /// <summary>إحدى الطرق الست — PayrollDistributionMethods.</summary>
    public string Method { get; set; } = PayrollDistributionMethods.Direct;
    /// <summary>بارامترات الطريقة JSON: percentage → {"percent": n}، fixed → {"amount": n}،
    /// formula → {"expression": "..."}، وباقي الطرق {}.</summary>
    public string Params { get; set; } = "{}";
    public bool IsActive { get; set; } = true;
    public int Version { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}
