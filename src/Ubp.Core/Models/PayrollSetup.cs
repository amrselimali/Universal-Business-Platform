namespace Ubp.Core.Models;

/// <summary>
/// إعداد المرتبات الأولي: خطوات الإعداد وحالتها من البيانات الفعلية،
/// والإعداد الجاهز بضغطة واحدة الذي يكتب قيماً شائعة في الإعدادات القائمة
/// فقط (سياسات الوردية، سياسة خصم الغياب، قواعد الفحوصات والبوابات،
/// إيقاف عمولة غير المحصّل) — لا قواعد حساب جديدة ولا بنود ولا ورديات
/// تُنشأ، وكل قيمة قابلة للتعديل بعدها من شاشتها الأصلية.
/// </summary>
public static class PayrollSetupStepCodes
{
    public const string ItemsPolicies = "items_policies";
    public const string Employees = "employees";
    public const string Shifts = "shifts";
    public const string AttendanceRules = "attendance_rules";
    public const string Commissions = "commissions";
    public const string Validation = "validation";
    public const string NetRounding = "net_rounding";
    public const string Permissions = "permissions";
}

/// <summary>أعداد فعلية تُحسب منها حالة خطوات إعداد المرتبات.</summary>
public sealed class PayrollSetupCounts
{
    public int ActiveItems { get; set; }
    public int ActivePolicies { get; set; }
    public int ActiveEmployees { get; set; }
    /// <summary>موظفون نشطون ملف مرتباتهم معتمد (status = approved).</summary>
    public int ApprovedEmployees { get; set; }
    /// <summary>موظفون نشطون لهم بند مرتبات مفعّل واحد على الأقل.</summary>
    public int EmployeesWithActiveItems { get; set; }
    public int ActiveShifts { get; set; }
    /// <summary>موظفون نشطون مسندة لهم وردية سارية اليوم.</summary>
    public int AssignedEmployees { get; set; }
    /// <summary>ورديات نشطة قواعد الحضور الإضافية الشائعة مفعّلة عليها كلها.</summary>
    public int ShiftsWithCommonRules { get; set; }
    /// <summary>سياسة خصم غياب سارية مفاتيح اليوم المفقود الأربعة مفعّلة عليها.</summary>
    public bool MissingDayEnabled { get; set; }
    public bool CommissionEngineEnabled { get; set; }
    public bool CommissionItemSet { get; set; }
    public int ActiveCommissionRules { get; set; }
    public int ActiveCommissionExceptions { get; set; }
    public int EnabledChecks { get; set; }
    public int TotalChecks { get; set; }
    /// <summary>تقريب صرف الصافي مفعّل فعلاً في إعدادات المخرجات (0294).</summary>
    public bool NetRoundingEnabled { get; set; }
    /// <summary>قيمة تقريب الصافي المضبوطة: يُقرَّب الصافي لأقرب مضاعف لها.</summary>
    public decimal NetRoundingStep { get; set; }
    /// <summary>شاشات جديدة (عمولات/فحوصات/إعداد) لها منح عرض واحد على الأقل.</summary>
    public int PermissionScreensGranted { get; set; }
    public int PermissionScreensTotal { get; set; } = 3;
}

/// <summary>خطوة إعداد واحدة: تم/ناقص مع الأعداد التي بُنيت عليها الحالة.</summary>
public sealed record PayrollSetupStep(string Code, bool IsDone, PayrollSetupCounts Counts);

public static class PayrollSetupSteps
{
    /// <summary>حالة كل خطوة من الأعداد الفعلية — بلا أي منطق حساب مرتبات.</summary>
    public static IReadOnlyList<PayrollSetupStep> Build(PayrollSetupCounts c) => new[]
    {
        new PayrollSetupStep(PayrollSetupStepCodes.ItemsPolicies,
            c.ActiveItems > 0 && c.ActivePolicies > 0, c),
        new PayrollSetupStep(PayrollSetupStepCodes.Employees,
            c.ActiveEmployees > 0
                && c.ApprovedEmployees >= c.ActiveEmployees
                && c.EmployeesWithActiveItems >= c.ActiveEmployees, c),
        new PayrollSetupStep(PayrollSetupStepCodes.Shifts,
            c.ActiveShifts > 0 && c.ActiveEmployees > 0
                && c.AssignedEmployees >= c.ActiveEmployees, c),
        new PayrollSetupStep(PayrollSetupStepCodes.AttendanceRules,
            c.ActiveShifts > 0 && c.ShiftsWithCommonRules >= c.ActiveShifts
                && c.MissingDayEnabled, c),
        new PayrollSetupStep(PayrollSetupStepCodes.Commissions,
            c.CommissionEngineEnabled && c.CommissionItemSet
                && c.ActiveCommissionRules > 0, c),
        new PayrollSetupStep(PayrollSetupStepCodes.Validation,
            c.TotalChecks > 0 && c.EnabledChecks > 0, c),
        // تقريب صرف الصافي خطوة واضحة بحالته الحقيقية: مفعّل بقيمته أو
        // غير مفعّل — فلا يفاجأ المستخدم بصافي غير مقرب دون أن يرى السبب.
        new PayrollSetupStep(PayrollSetupStepCodes.NetRounding,
            c.NetRoundingEnabled && c.NetRoundingStep > 0, c),
        new PayrollSetupStep(PayrollSetupStepCodes.Permissions,
            c.PermissionScreensTotal > 0
                && c.PermissionScreensGranted >= c.PermissionScreensTotal, c)
    };
}

/// <summary>
/// قيم الإعداد الجاهز الشائعة. تُكتب في الإعدادات القائمة فقط؛ النسب
/// والجداول والحدود المضبوطة لا تُمسّ، ولا يُفعَّل محرك عمولات بلا بند.
/// </summary>
public static class PayrollSetupPreset
{
    /// <summary>المقسوم الثابت الشائع لخصم اليوم.</summary>
    public const decimal DayDeductionDivisor = 30m;

    /// <summary>هل قواعد الحضور الإضافية الشائعة مفعّلة كلها على الوردية؟</summary>
    public static bool HasCommonAttendanceRules(AttendanceShift shift) =>
        PayrollDayDeductionBases.Normalize(shift.DayDeductionBasis)
            == PayrollDayDeductionBases.FixedDivisor
        && shift.DayDeductionDivisor is > 0
        && shift.IncompletePunchEnabled
        && shift.ApplyRulesInCycle
        && shift.PaidLeaveClearsAbsence
        && PayrollNoAttendanceAlertModes.Normalize(shift.NoAttendanceAlertMode)
            != PayrollNoAttendanceAlertModes.Off;

    /// <summary>
    /// يضبط القواعد الشائعة على سياسة وردية قائمة: مقسوم ثابت 30، استكمال
    /// بصمة ناقصة، تطبيق داخل الدورة، إجازة مدفوعة تمسح غياب، تنبيه بلا
    /// حضور. بقية حقول الوردية (معاملات، عطلات، سماح، شرائح) لا تُمسّ.
    /// </summary>
    public static void ApplyToShift(AttendanceShift shift)
    {
        shift.DayDeductionBasis = PayrollDayDeductionBases.FixedDivisor;
        shift.DayDeductionDivisor = DayDeductionDivisor;
        shift.IncompletePunchEnabled = true;
        shift.ApplyRulesInCycle = true;
        shift.PaidLeaveClearsAbsence = true;
        shift.NoAttendanceAlertMode = PayrollNoAttendanceAlertModes.Warning;
    }

    /// <summary>مفاتيح اليوم المفقود الأربعة باستثناءاتها مفعّلة كلها؟</summary>
    public static bool HasMissingDayKeys(PayrollItemPolicy policy) =>
        policy.MissingDayAsAbsence && policy.OnlyTimeManaged
        && policy.ExcludeWeekends && policy.ExcludeApprovedLeaves;

    /// <summary>
    /// يفعّل مفاتيح اليوم المفقود الأربعة على سياسة خصم الغياب القائمة.
    /// بارامترات السياسة (نسب/أسس/أيام عطلة) لا تُمسّ.
    /// </summary>
    public static void ApplyToAbsencePolicy(PayrollItemPolicy policy)
    {
        policy.MissingDayAsAbsence = true;
        policy.OnlyTimeManaged = true;
        policy.ExcludeWeekends = true;
        policy.ExcludeApprovedLeaves = true;
    }

    /// <summary>
    /// يفعّل تقريب صرف الصافي في إعدادات المخرجات القائمة بقيمته
    /// المضبوطة كما هي — لا يغيّر القيمة ولا بقية إعدادات المخرجات؛
    /// وقيمة غير صالحة (صفر أو أقل) تعود لافتراضي النموذج القائم.
    /// </summary>
    public static void ApplyToOutputSettings(PayrollOutputSettings settings)
    {
        settings.NetRoundingEnabled = true;
        if (settings.NetRoundingStep <= 0)
            settings.NetRoundingStep = new PayrollOutputSettings().NetRoundingStep;
    }

    /// <summary>
    /// الفحوصات والبوابات الأساسية التي يفعّلها الإعداد الجاهز بشدّة تنبيه
    /// (لا منع) — حدودها ونطاق تطبيقها المضبوطان لا يُمسّان.
    /// </summary>
    public static IReadOnlyList<string> BasicCheckCodes { get; } = new[]
    {
        PayrollCheckCodes.ExecutionWithoutRevenue,
        PayrollCheckCodes.AttendanceWithoutExecution,
        PayrollCheckCodes.ExecutionWithoutAttendance,
        PayrollCheckCodes.UnitPriceOutOfRange,
        PayrollCheckCodes.SuspectDeductions,
        PayrollCheckCodes.GateIncompletePunches,
        PayrollCheckCodes.GateHeldCommissions,
        PayrollCheckCodes.GateMissingEmployeeData,
        PayrollCheckCodes.GatePrecalcVerification
    };
}

/// <summary>
/// بند واحد في قائمة ما سيغيّره الإعداد الجاهز قبل التطبيق: كود للترجمة،
/// عدد متأثر، وهل هو خطوة ناقصة (لا سياسة/لا بند) بدل تغيير فعلي،
/// وقيمة عشرية عند الحاجة (قيمة تقريب الصافي التي ستُفعَّل بها).
/// </summary>
public sealed record PayrollSetupPreviewItem(string Code, int Count, bool IsMissing,
    decimal Value = 0m);

public static class PayrollSetupPreviewCodes
{
    public const string Shifts = "shifts";
    public const string ShiftsMissing = "shifts_missing";
    public const string MissingDay = "missing_day";
    public const string MissingDayMissing = "missing_day_missing";
    public const string Checks = "checks";
    public const string HoldUncollected = "hold_uncollected";
    public const string HoldUncollectedMissing = "hold_uncollected_missing";
    public const string NetRounding = "net_rounding";
    public const string NetRoundingOn = "net_rounding_on";
}
