namespace Ubp.Core.Models;

/// <summary>أساس راتب حد السلفة — الراتب الإجمالي أو التأميني للعقد المعتمد.</summary>
public static class PayrollLoanLimitBases
{
    public const string Gross = "gross";
    public const string Insurable = "insurable";

    public static bool IsValid(string? value) => value is Gross or Insurable;
    public static string Normalize(string? value) => IsValid(value) ? value! : Gross;
}

/// <summary>
/// نطاق حد السلفة — على مجموع القائم (سلف مصروفة + جزاءات مفتوحة) أو على
/// السلف المصروفة فقط. القيمة الافتراضية المزروعة 'total_outstanding'
/// (قرار البند 8 رقم 3 — يغلب نص الميجريشن في الخطة).
/// </summary>
public static class PayrollLoanLimitScopes
{
    public const string TotalOutstanding = "total_outstanding";
    public const string AdvanceOnly = "advance_only";

    public static bool IsValid(string? value) => value is TotalOutstanding or AdvanceOnly;
    public static string Normalize(string? value) =>
        IsValid(value) ? value! : TotalOutstanding;
}

/// <summary>
/// وضع اعتماد السلفة عند الإنشاء — 'draft' (مسودة بانتظار الاعتماد والصرف)
/// أو 'immediate' (اعتماد وصرف فوري في نفس الخطوة). الافتراضي 'draft'
/// (البند (أ)) فيُحفظ السلوك الحالي كما هو بلا تغيير صامت.
/// </summary>
public static class PayrollLoanApprovalModes
{
    public const string Draft = "draft";
    public const string Immediate = "immediate";

    public static bool IsValid(string? value) => value is Draft or Immediate;
    public static string Normalize(string? value) => IsValid(value) ? value! : Draft;
}

/// <summary>
/// سياسة السلف — صف واحد على مستوى الشركة (جدول payroll_loan_settings، 0249).
/// كل القيم يضبطها المستخدم من قسم «سياسة السلف» في شاشة السلف — لا ثوابت
/// سلوك في الكود؛ والقيم أدناه هي افتراضيات القراءة عند غياب الصف فقط
/// (تطابق البذر في 0249).
/// </summary>
public sealed class PayrollLoanSettings
{
    /// <summary>الحد الأقصى أشهراً من الراتب الشهري (الافتراضي 3).</summary>
    public decimal MaxMonths { get; set; } = 3m;
    /// <summary>سقف مطلق اختياري — الحد هو الأدنى منه ومن حد الأشهر إن وُجد.</summary>
    public decimal? MaxAmount { get; set; }
    /// <summary>'gross' (الراتب الإجمالي) أو 'insurable' (الراتب التأميني).</summary>
    public string LimitBasis { get; set; } = PayrollLoanLimitBases.Gross;
    /// <summary>السماح بسلفة ثانية قائمة للموظف نفسه (الافتراضي ممنوعة).</summary>
    public bool AllowMultipleOpen { get; set; }
    /// <summary>'total_outstanding' أو 'advance_only'.</summary>
    public string LimitScope { get; set; } = PayrollLoanLimitScopes.TotalOutstanding;
    /// <summary>عدد أقساط الخطة التلقائية عند الصرف (الافتراضي 3) — البند 9.</summary>
    public int DefaultInstallments { get; set; } = 3;
    /// <summary>كل كم شهر قسط (الافتراضي 1) — البند 9.</summary>
    public int DefaultEveryMonths { get; set; } = 1;
    /// <summary>أول استحقاق بعد كم شهر من تاريخ المستند (الافتراضي 1) — البند 9.</summary>
    public int FirstDueInMonths { get; set; } = 1;
    /// <summary>
    /// وضع الاعتماد عند الإنشاء — 'draft' (مسودة بانتظار الاعتماد والصرف،
    /// الافتراضي) أو 'immediate' (اعتماد وصرف فوري) — البند (أ).
    /// </summary>
    public string ApprovalMode { get; set; } = PayrollLoanApprovalModes.Draft;
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    public static PayrollLoanSettings Defaults() => new();
}
