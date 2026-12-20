namespace Ubp.Core.Models;

public static class PayrollRunStatuses
{
    public const string Draft = "draft";
    public const string Calculating = "calculating";
    public const string Calculated = "calculated";
    /// <summary>توجد أخطاء/استثناءات مانعة تتطلب معالجة قبل المراجعة.</summary>
    public const string NeedsCorrection = "needs_correction";
    public const string UnderReview = "under_review";
    public const string Approved = "approved";
    public const string Posted = "posted";
    public const string PartiallyPaid = "partially_paid";
    public const string Paid = "paid";
    public const string Closed = "closed";
    public const string Cancelled = "cancelled";
}

public sealed class PayrollRun
{
    public Guid Id { get; set; }
    public string Status { get; set; } = PayrollRunStatuses.Draft;
    /// <summary>نوع الدورة: REGULAR أو ADJUSTMENT (بند 12.3).</summary>
    public string RunType { get; set; } = PayrollRunTypes.Regular;
    /// <summary>الدورة الأصلية عند إنشاء دورة تسوية تصحيحية.</summary>
    public Guid? SourceRunId { get; set; }
    /// <summary>فرع الدورة (البند 7): إلزامي للدورات الجديدة؛ NULL للدورات القديمة
    /// التي تحتفظ بسلوك «كل فروع المستخدم».</summary>
    public Guid? BranchId { get; set; }
    /// <summary>مجموعة الدورة (البندان 6+7): اختيارية؛ إن حُددت تُحسب الدورة
    /// لأعضاء المجموعة فقط داخل فرع الدورة.</summary>
    public Guid? GroupId { get; set; }
    /// <summary>اسم الفرع للعرض فقط — يُملأ من المستودع بضم branches (ليس عموداً).</summary>
    public string? BranchName { get; set; }
    /// <summary>اسم المجموعة للعرض فقط — يُملأ من المستودع بضم payroll_groups (ليس عموداً).</summary>
    public string? GroupName { get; set; }
    public DateOnly SalaryFrom { get; set; }
    public DateOnly SalaryTo { get; set; }
    public DateOnly VariablesFrom { get; set; }
    public DateOnly VariablesTo { get; set; }
    public DateOnly? ExpectedPaymentDate { get; set; }
    /// <summary>لحظة قطع بيانات المصادر (Data Cutoff) — لا تُقرأ أي حركة بعدها في هذه الدورة.</summary>
    public DateTime? CutoffAt { get; set; }
    /// <summary>نهاية فترة المتغيرات قبل قصّها عند القطع — للعرض/الفحص
    /// فقط (0305)، تُملأ في نسخة الفحص ولا تُخزَّن.</summary>
    public DateOnly? VariablesToBeforeCutoff { get; set; }
    /// <summary>منشئ الدورة — أساس فصل المهام عند الاعتماد.</summary>
    public Guid? CreatedBy { get; set; }
    public int Version { get; set; }
}

public static class PayrollIssueSeverities
{
    /// <summary>يمنع الاعتماد والترحيل.</summary>
    public const string Critical = "critical";
    /// <summary>يمنع إكمال حساب الموظف/الدورة.</summary>
    public const string Blocking = "blocking";
    /// <summary>يتطلب مراجعة أو تجاوزاً بصلاحية وسبب.</summary>
    public const string Warning = "warning";
    /// <summary>لا يمنع.</summary>
    public const string Info = "info";
}

public sealed class PayrollRunIssue
{
    public Guid Id { get; set; }
    public Guid PayrollRunId { get; set; }
    public string Severity { get; set; } = "warning";
    public string Code { get; set; } = "";
    /// <summary>نص الملاحظة بالعربية الواضحة (0304) — بلا أكواد تقنية.</summary>
    public string Message { get; set; } = "";
    /// <summary>نص الملاحظة بالإنجليزية الواضحة (0304)؛ فارغ في الصفوف القديمة.</summary>
    public string? MessageEn { get; set; }
    public bool IsOverridden { get; set; }

    /// <summary>تعليق حر على الملاحظة (0311) — يُحفظ من شاشة ملاحظات الدورة.</summary>
    public string? Comment { get; set; }

    /// <summary>موافقة على الملاحظة (0311) — تُغلقها مثل التجاوز.</summary>
    public bool IsApproved { get; set; }

    /// <summary>الملاحظة مغلقة بموافقة أو تجاوز (أي منهما) — 0311.</summary>
    public bool IsClosed => IsApproved || IsOverridden;

    /// <summary>النص المعروض حسب لغة الواجهة؛ القديم بلا إنجليزي يُعرض كما هو.</summary>
    public string DisplayMessage(bool english) =>
        english && !string.IsNullOrWhiteSpace(MessageEn) ? MessageEn! : Message;
    public string? OverrideReason { get; set; }
}

public sealed class PayrollResult
{
    public Guid Id { get; set; }
    public Guid PayrollRunId { get; set; }
    public Guid EmployeeId { get; set; }
    /// <summary>كود الموظف للعرض فقط (ضم employees في قراءة النتائج — ليس عموداً).</summary>
    public string? EmployeeCode { get; set; }
    /// <summary>اسم الموظف للعرض فقط — لا يُخزَّن في payroll_results.</summary>
    public string? EmployeeName { get; set; }
    /// <summary>الكود اليدوي لترتيب الموظف في الكشوف (0289) — للعرض/الترتيب فقط.</summary>
    public string? ManualSortCode { get; set; }
    public string CurrencyCode { get; set; } = "";
    public decimal GrossAmount { get; set; }
    public decimal DeductionsAmount { get; set; }
    public decimal NetAmount { get; set; }
    public string CalculationVersion { get; set; } = "";
}

public sealed class PayrollResultDetail
{
    public Guid Id { get; set; }
    public Guid PayrollResultId { get; set; }
    public string ItemCode { get; set; } = "";
    public decimal Amount { get; set; }
    public string? FormulaReference { get; set; }
    /// <summary>اسم البند للعرض — يُملأ بضم payroll_items على الكود (ليس عموداً).</summary>
    public string? ItemNameAr { get; set; }
    /// <summary>اسم البند بالإنجليزية للعرض — يُملأ بضم payroll_items (ليس عموداً).</summary>
    public string? ItemNameEn { get; set; }
    /// <summary>
    /// طبيعة البند للعرض (addition/deduction) — تُملأ بضم payroll_items؛
    /// null لسطور معلوماتية بلا بند (تكلفة صاحب عمل/أوعية).
    /// </summary>
    public string? ItemNature { get; set; }
    /// <summary>الكود اليدوي لترتيب البند في الأعمدة (0293) — يُملأ بضم
    /// payroll_items؛ null لبند غير مرقّم أو سطر نظامي بلا بند.</summary>
    public int? ItemManualSortCode { get; set; }
    /// <summary>هل يؤثر البند في الصافي — يُملأ بضم payroll_items؛
    /// null لسطر نظامي بلا بند، وfalse يعني بنداً معلوماتياً للعرض.</summary>
    public bool? ItemAffectsNetSalary { get; set; }
}

public static class PayrollRunEmployeeStatuses
{
    public const string Pending = "pending";
    public const string Calculating = "calculating";
    public const string Calculated = "calculated";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

/// <summary>
/// سجل تنفيذ الموظف داخل الدورة (payroll_run_employees) — بلا أي مبالغ:
/// المبالغ في payroll_results، وهذا السجل للحالة والمحاولات والاستئناف فقط.
/// </summary>
public sealed class PayrollRunEmployeeState
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public Guid EmployeeId { get; set; }
    /// <summary>بيانات الموظف وفرعه للعرض — تُملأ بضم employees/branches
    /// في ListRunEmployeesAsync حتى لا يعرض الجدول رقم الموظف الداخلي.</summary>
    public string? EmployeeCode { get; set; }
    public string? EmployeeNameAr { get; set; }
    public string? EmployeeNameEn { get; set; }
    public string? BranchNameAr { get; set; }
    public string? BranchNameEn { get; set; }
    public int RunSegment { get; set; } = 1;
    public Guid? BranchId { get; set; }
    public string CalculationStatus { get; set; } = PayrollRunEmployeeStatuses.Pending;
    public int Attempts { get; set; }
    public string? ErrorCode { get; set; }
    public string? EngineVersion { get; set; }
    public decimal? WorkDays { get; set; }
    public DateTime? CalculatedAt { get; set; }
    /// <summary>مراجعة حالة الموظف داخل نفس الدورة (0312): تعليق وموافقة
    /// وتجاوز تُحفظ على سجل الدورة نفسه وتبقى بعد إعادة الحساب.</summary>
    public string? ReviewComment { get; set; }
    public bool IsApproved { get; set; }
    public bool IsOverridden { get; set; }
}

public sealed class PayrollRunEmployeeStats
{
    public int Total { get; set; }
    public int Pending { get; set; }
    public int Calculating { get; set; }
    public int Calculated { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
}
