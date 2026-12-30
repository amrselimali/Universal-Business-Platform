namespace Ubp.Core.Models;

/// <summary>
/// المرحلة 3 (0288) — فحوصات المرتبات ومخرجاتها: أكواد الفحوصات
/// والبوابات، وإعدادات المخرجات، وخطة تقسيم السداد، والفئات النقدية.
/// كل حدّ وشدّة وتفعيل يُضبط من شاشة «فحوصات ومخرجات المرتبات»؛
/// والافتراضي معطّل فلا يتغير سلوك قائم حتى التفعيل.
/// </summary>
public static class PayrollCheckCodes
{
    public const string ExecutionWithoutRevenue = "execution_without_revenue";
    public const string AttendanceWithoutExecution = "attendance_without_execution";
    public const string ExecutionWithoutAttendance = "execution_without_attendance";
    public const string UnitPriceOutOfRange = "unit_price_out_of_range";
    public const string SuspectDeductions = "suspect_deductions";
    // تحققات 0304 الأربعة عشر — معطّلة افتراضياً كبقية الفحوصات.
    public const string NetChangeVsPrevious = "net_change_vs_previous";
    public const string ZeroPayWithActivity = "zero_pay_with_activity";
    public const string AbnormalDayHours = "abnormal_day_hours";
    public const string ExecutedSessionWithoutCommission = "executed_session_without_commission";
    public const string TwoCommissionItemsSameCategory = "two_commission_items_same_category";
    public const string DuplicateEmployeeRecord = "duplicate_employee_record";
    public const string ApprovedAdjustmentWithoutItem = "approved_adjustment_without_item";
    public const string AdjustmentInMultipleRuns = "adjustment_in_multiple_runs";
    public const string CommissionOnUncollectedRevenue = "commission_on_uncollected_revenue";
    public const string CommissionOverCap = "commission_over_cap";
    public const string DueLoanInstallmentNotInRun = "due_loan_installment_not_in_run";
    public const string HourlyEmployeeMissingRateOrHours = "hourly_employee_missing_rate_or_hours";
    public const string ResultLinesTotalMismatch = "result_lines_total_mismatch";
    public const string UnapprovedDraftsAffectingPayroll = "unapproved_drafts_affecting_payroll";
    // ثقوب 0305 — حضور غير معتمد، تسوية لم تدخل، وحدات غير مرحّلة،
    // تنفيذ له قاعدة بلا سطر عمولة، وسجلات لا تغطيها أي دورة.
    public const string UnapprovedAttendanceDays = "unapproved_attendance_days";
    public const string ApprovedAdjustmentNotApplied = "approved_adjustment_not_applied";
    public const string UnpostedMeterUnits = "unposted_meter_units";
    public const string ExecutionRuleWithoutCommissionEntry = "execution_rule_without_commission_entry";
    public const string RecordsWithoutCoveringRun = "records_without_covering_run";
    // 0307/0308 — كمية التنفيذ الواحد لتصنيفات مختارة عدّت الرقم المحدد.
    public const string ExecutedQuantityCategoryOverLimit =
        "executed_quantity_category_over_limit";
    public const string GateIncompletePunches = "gate_incomplete_punches";
    public const string GateHeldCommissions = "gate_held_commissions";
    public const string GateMissingEmployeeData = "gate_missing_employee_data";
    public const string GatePrecalcVerification = "gate_precalc_verification";

    /// <summary>فحوصات البيانات (بلا نتائج دورة) — تصلح قبل الحساب وقبل الاعتماد.</summary>
    public static readonly string[] DataChecks =
    {
        ExecutionWithoutRevenue, AttendanceWithoutExecution,
        ExecutionWithoutAttendance, UnitPriceOutOfRange,
        AbnormalDayHours, ExecutedSessionWithoutCommission,
        TwoCommissionItemsSameCategory, DuplicateEmployeeRecord,
        ApprovedAdjustmentWithoutItem, HourlyEmployeeMissingRateOrHours,
        UnapprovedDraftsAffectingPayroll, UnapprovedAttendanceDays,
        ApprovedAdjustmentNotApplied, UnpostedMeterUnits,
        ExecutionRuleWithoutCommissionEntry, RecordsWithoutCoveringRun,
        ExecutedQuantityCategoryOverLimit
    };

    public static readonly string[] PreApprovalChecks =
    {
        ExecutionWithoutRevenue, AttendanceWithoutExecution,
        ExecutionWithoutAttendance, UnitPriceOutOfRange, SuspectDeductions,
        NetChangeVsPrevious, ZeroPayWithActivity, AbnormalDayHours,
        ExecutedSessionWithoutCommission, TwoCommissionItemsSameCategory,
        DuplicateEmployeeRecord, ApprovedAdjustmentWithoutItem,
        AdjustmentInMultipleRuns, CommissionOnUncollectedRevenue,
        CommissionOverCap, DueLoanInstallmentNotInRun,
        HourlyEmployeeMissingRateOrHours, ResultLinesTotalMismatch,
        UnapprovedDraftsAffectingPayroll, UnapprovedAttendanceDays,
        ApprovedAdjustmentNotApplied, UnpostedMeterUnits,
        ExecutionRuleWithoutCommissionEntry, RecordsWithoutCoveringRun,
        ExecutedQuantityCategoryOverLimit
    };

    public static readonly string[] Gates =
    {
        GateIncompletePunches, GateHeldCommissions,
        GateMissingEmployeeData, GatePrecalcVerification
    };

    /// <summary>كود ملاحظة الدورة لنتائج الفحص (بادئة VAL_ لتمييزها وإعادة توليدها).</summary>
    public static string IssueCode(string checkCode) =>
        "VAL_" + checkCode.ToUpperInvariant();
}

public static class PayrollCheckPhases
{
    public const string PreApproval = "pre_approval";
    public const string PreCalculation = "pre_calculation";
}

public static class PayrollCheckAppliesTo
{
    /// <summary>المنفّذون فقط (is_service_executor) — «الموظفون المعنيون».</summary>
    public const string Executors = "executors";
    public const string AllActive = "all_active";
    public static bool IsValid(string? value) =>
        value is Executors or AllActive;
}

/// <summary>قاعدة فحص/بوابة واحدة كما تُضبط من الشاشة.</summary>
public sealed class PayrollCheckRule
{
    public string CheckCode { get; set; } = "";
    public string Phase { get; set; } = PayrollCheckPhases.PreApproval;
    public bool IsEnabled { get; set; }
    /// <summary>warning = تنبيه، blocking = مانعة (تمنع الحساب/الاعتماد).</summary>
    public string Severity { get; set; } = PayrollIssueSeverities.Warning;
    public decimal? ThresholdValue { get; set; }
    public decimal? ThresholdValue2 { get; set; }
    public string AppliesTo { get; set; } = PayrollCheckAppliesTo.Executors;
    /// <summary>
    /// أول تصنيف مختار (0307) — يُبقى متزامناً مع ItemCategoryIds
    /// توافقاً مع الإعداد القديم بتصنيف واحد.
    /// </summary>
    public Guid? ItemCategoryId { get; set; }
    /// <summary>تصنيفات الأصناف المختارة للفحص (0308) — أكثر من تصنيف.</summary>
    public List<Guid> ItemCategoryIds { get; set; } = new();

    /// <summary>
    /// التصنيفات الفعالة: القائمة إن فيها اختيار، وإلا التصنيف الواحد
    /// القديم وحده — فإعداد ما قبل 0308 يبقى يعمل كما هو.
    /// </summary>
    public List<Guid> EffectiveItemCategoryIds() =>
        ItemCategoryIds.Where(id => id != Guid.Empty).Distinct().ToList()
            is { Count: > 0 } ids ? ids
        : ItemCategoryId is { } single && single != Guid.Empty
            ? new List<Guid> { single } : new List<Guid>();
}

/// <summary>نتيجة فحص واحدة بالدليل — تُسجَّل ملاحظة على الدورة بلا أي خصم تلقائي.</summary>
public sealed record PayrollCheckFinding(
    string CheckCode, string Severity, Guid? EmployeeId, string Message,
    string? MessageEn = null);

/// <summary>نطاق سعر وحدة تنفيذ لصنف واحد (يتغلب على النطاق العام).</summary>
public sealed class PayrollItemPriceRange
{
    public Guid ItemId { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemNameAr { get; set; }
    public decimal? MinPrice { get; set; }
    public decimal? MaxPrice { get; set; }
    public bool IsEnabled { get; set; } = true;
}

/// <summary>إعدادات مخرجات المرتبات (صف واحد) — كلها من الشاشة.</summary>
public sealed class PayrollOutputSettings
{
    public bool ShowRegisterTotals { get; set; } = true;
    /// <summary>إخفاء الموظف الذي كل أعمدته صفر من كشف الدورة وتصديره (0370) — عرض فقط، مطفأ افتراضياً.</summary>
    public bool HideZeroEmployees { get; set; }
    public bool GroupAttendanceItems { get; set; }
    public string AttendanceGroupLabelAr { get; set; } = "بنود الحضور";
    public string AttendanceGroupLabelEn { get; set; } = "Attendance items";
    /// <summary>حساب مصروف عمولة التحويل — إلزامي قبل تنفيذ خطة بها عمولة.</summary>
    public Guid? TransferFeeAccountId { get; set; }
    /// <summary>تقريب صرف فعلي لصافي المرتب (0294) — مفعّل افتراضياً.</summary>
    public bool NetRoundingEnabled { get; set; } = true;
    /// <summary>قيمة تقريب الصافي: يُقرَّب لأقرب مضاعف لها (0294).</summary>
    public decimal NetRoundingStep { get; set; } = 5m;
    /// <summary>خطوة التقريب الفعالة للحساب: صفر عند الإيقاف.</summary>
    public decimal EffectiveNetRoundingStep =>
        NetRoundingEnabled && NetRoundingStep > 0 ? NetRoundingStep : 0m;
}

/// <summary>فئة نقدية واحدة لتفصيل صرف النقدية.</summary>
public sealed class PayrollCashDenomination
{
    public Guid Id { get; set; }
    public decimal Value { get; set; }
    public string? LabelAr { get; set; }
    public string? LabelEn { get; set; }
    public int SortOrder { get; set; }
    public bool IsEnabled { get; set; } = true;
}

/// <summary>سطر خطة سداد: مبلغ لموظف بطريقة محددة صراحة + عمولة تحويل مدخلة.</summary>
public sealed class PayrollPaymentPlanLine
{
    public Guid Id { get; set; }
    public Guid PayrollRunId { get; set; }
    public Guid EmployeeId { get; set; }
    public string? EmployeeCode { get; set; }
    public string? EmployeeNameAr { get; set; }
    public string MethodCode { get; set; } = "";
    /// <summary>معرّف طريقة الخزينة (0314) — يحلّ غموض الكود 'DEFAULT' بين الخزائن.</summary>
    public Guid? TreasuryMethodId { get; set; }
    public decimal Amount { get; set; }
    public decimal TransferFee { get; set; }
    /// <summary>رقم الحساب/المحفظة من إعدادات سداد ملف الموظف وقت التعبئة (0376)، قابل لتعديله استثناءً في سطر هذه الدورة فقط.</summary>
    public string? AccountReference { get; set; }
    public string? Notes { get; set; }
    /// <summary>الكود اليدوي للموظف للعرض فقط (ضم employees — ليس عموداً في الخطة).
    /// وسيلة تعريف المكررين بأكواد مختلفة في خطة الصرف الموحدة وحدها.</summary>
    public string? ManualSortCode { get; set; }
    /// <summary>تصنيف صرف الموظف للعرض والفلترة فقط (0377) — لا يغيّر طريقة الصرف.</summary>
    public Guid? PaymentCategoryId { get; set; }
    public string? PaymentCategoryName { get; set; }
    /// <summary>اسم طريقة الخزينة وخزينتها للعرض فقط (ضم treasury_methods/treasuries).</summary>
    public string? MethodNameAr { get; set; }
    public string? TreasuryName { get; set; }
    /// <summary>المصروف فعلاً من هذا السطر (دفعات مرتبطة به) — للعرض فقط.</summary>
    public decimal PaidAmount { get; set; }
    /// <summary>المتبقي غير المصروف من السطر.</summary>
    public decimal RemainingAmount => Amount - PaidAmount;
}

/// <summary>تصنيف صرف مرتبات يسميه صاحب المشروع (0377) لفلترة خطة الصرف
/// الموحدة وربط الموظفين به — كل موظف يُصرف بطريقته المسجلة كما هي.</summary>
public sealed class PayrollPaymentCategory
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public bool IsActive { get; set; } = true;
}

/// <summary>عمود فرع في خطة الصرف الموحدة.</summary>
public sealed record PayrollUnifiedPlanBranch(Guid BranchId, string BranchName);

/// <summary>خيار فلترة بطريقة صرف في خطة الصرف الموحدة.</summary>
public sealed record PayrollUnifiedPlanMethod(string Key, string Label);

/// <summary>
/// صف موظف واحد في خطة الصرف الموحدة عبر دورات غير مصروفة مختارة:
/// المكررون بأكواد مختلفة ونفس الكود اليدوي صف واحد (في الصرف فقط)،
/// وكل فرع في عمود وعمود الإجمالي بجانبها.
/// </summary>
public sealed class PayrollUnifiedPlanRow
{
    public string? ManualSortCode { get; set; }
    public string EmployeeLabel { get; set; } = "";
    public string MethodsLabel { get; set; } = "";
    public string? CategoryLabel { get; set; }
    public Dictionary<Guid, decimal> BranchAmounts { get; set; } = new();
    public decimal Total => BranchAmounts.Values.Sum();
}

/// <summary>خطة الصرف الموحدة: أعمدة الفروع وخيارات الطرق وصفوف الموظفين.</summary>
public sealed class PayrollUnifiedPaymentPlan
{
    public IReadOnlyList<PayrollUnifiedPlanBranch> Branches { get; set; } =
        Array.Empty<PayrollUnifiedPlanBranch>();
    public IReadOnlyList<PayrollUnifiedPlanMethod> Methods { get; set; } =
        Array.Empty<PayrollUnifiedPlanMethod>();
    public IReadOnlyList<PayrollPaymentCategory> Categories { get; set; } =
        Array.Empty<PayrollPaymentCategory>();
    public IReadOnlyList<PayrollUnifiedPlanRow> Rows { get; set; } =
        Array.Empty<PayrollUnifiedPlanRow>();
}

/// <summary>
/// نتيجة «تعبئة من إعدادات السداد» في خطة سداد الدورة (0309): عدد الموظفين المكتملين
/// والسطور المضافة، ومن تُخطّي لعدم وجود إعدادات، ومن تُخطّي لأن الفرق لا يطابق صافيه.
/// لا توزيع ولا تسوية تلقائية — الفرق يُعرض للمستخدم فقط.
/// </summary>
public sealed class PayrollPaymentPlanFillResult
{
    public int FilledEmployees { get; set; }
    public int LinesAdded { get; set; }
    public int SkippedNoSettings { get; set; }
    public int SkippedAlreadyPlanned { get; set; }
    public List<PayrollPaymentPlanFillMismatch> Mismatches { get; set; } = new();
}

/// <summary>موظف لم تُعبَّأ خطته لأن مجموع إعداداته لا يساوي صافي الموجب.</summary>
public sealed record PayrollPaymentPlanFillMismatch(string EmployeeCode, string EmployeeName,
    decimal NetAmount, decimal PlannedAmount)
{
    public decimal Difference => NetAmount - PlannedAmount;
}

/// <summary>سطر تفصيل فئات نقدية لمبلغ نقدي.</summary>
public sealed record PayrollCashBreakdownLine(decimal Value, string? Label, int Count)
{
    public decimal Total => Value * Count;
}

/// <summary>
/// تفصيل مبلغ نقدي على الفئات المفعّلة (الأكبر أولاً) مع باقٍ لا تغطيه
/// أي فئة — الباقي يُعرض صراحة ولا يُقرَّب بصمت.
/// </summary>
public static class PayrollCashBreakdown
{
    public static (IReadOnlyList<PayrollCashBreakdownLine> Lines, decimal Remainder)
        Compute(decimal amount, IEnumerable<PayrollCashDenomination> denominations,
            bool arabic = true)
    {
        var lines = new List<PayrollCashBreakdownLine>();
        var remaining = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        foreach (var denomination in denominations
                     .Where(d => d.IsEnabled && d.Value > 0)
                     .OrderByDescending(d => d.Value))
        {
            if (remaining < denomination.Value) continue;
            var count = (int)Math.Floor(remaining / denomination.Value);
            if (count <= 0) continue;
            lines.Add(new PayrollCashBreakdownLine(denomination.Value,
                arabic ? denomination.LabelAr : denomination.LabelEn, count));
            remaining = Math.Round(remaining - count * denomination.Value, 2,
                MidpointRounding.AwayFromZero);
        }
        return (lines, remaining);
    }
}
