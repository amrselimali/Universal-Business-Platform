namespace Ubp.Core.Models;

/// <summary>أساس حساب المجدول في الوردية: توقيت الوردية أو مواعيد الموظفين — 0272/0273.</summary>
public static class AttendanceShiftBases
{
    /// <summary>المجدول من توقيت الوردية نفسها (بداية/نهاية − راحة) — الافتراضي.</summary>
    public const string Shift = "shift";

    /// <summary>
    /// المجدول من نوافذ دوام الموظف المسجلة في شاشة مواعيد الموظفين (appointments):
    /// تُجمع دقائق مواعيد اليوم (غير الملغاة وغير الإجازة).
    /// </summary>
    public const string Appointments = "appointments";

    public static readonly IReadOnlyList<string> All = new[] { Shift, Appointments };

    /// <summary>يعيد قيمة معتمدة؛ أي قيمة أخرى تعود إلى «توقيت الوردية».</summary>
    public static string Normalize(string? value) =>
        string.Equals(value?.Trim(), Appointments, StringComparison.OrdinalIgnoreCase) ? Appointments : Shift;

    /// <summary>هل يُحسب المجدول من مواعيد الموظفين بدل توقيت الوردية؟</summary>
    public static bool UsesAppointments(string? value) => Normalize(value) == Appointments;
}

/// <summary>تعريف وردية عمل (attendance_shifts): أوقات، سماح، راحة، وأساسا التأخير والإضافي.</summary>
public sealed class AttendanceShift
{
    public Guid Id { get; set; }
    public Guid? CompanyId { get; set; }
    public Guid? BranchId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string StartTime { get; set; } = "09:00";
    public string EndTime { get; set; } = "17:00";
    public bool CrossesMidnight { get; set; }
    public int BreakMinutes { get; set; }
    public int GraceMinutes { get; set; }
    public int OvertimeAfterMinutes { get; set; }
    /// <summary>
    /// أساس حساب **التأخير/الغياب** فقط: shift (توقيت الوردية) أو appointments
    /// (مواعيد الموظفين). لا يؤثر على حساب الإضافي — 0273.
    /// </summary>
    public string LateBasis { get; set; } = AttendanceShiftBases.Shift;

    /// <summary>
    /// أساس حساب **الإضافي** فقط: shift (بعد عدد ساعات الوردية) أو appointments
    /// (بعد مواعيد الموظفين). لا يؤثر على حساب التأخير — 0273.
    /// </summary>
    public string OvertimeBasis { get; set; } = AttendanceShiftBases.Shift;

    /// <summary>
    /// حضور يوم عطلة نهاية الأسبوع يُحتسب **ساعات إضافي** بمعامل العطلة (ولا غياب فيه) — 0275.
    /// الافتراضي false فلا تغيير لأي وردية قائمة.
    /// </summary>
    public bool WeekendAsOvertime { get; set; }

    /// <summary>
    /// معامل يوم العطلة: 'double' (2)، 'overtime' (نفس معامل الإضافي من قاعدة الحضور)،
    /// 'normal' (بلا مضاعفة) — 0275.
    /// </summary>
    public string WeekendMultiplierMode { get; set; } = PayrollWeekendMultiplierModes.Double;

    /// <summary>مفتاح الوردية: false = «لا يوجد إضافي» لهذه الوردية — 0275.</summary>
    public bool OvertimeEnabled { get; set; } = true;

    /// <summary>مفتاح الوردية: false = «لا يوجد خصم تأخيرات» لهذه الوردية — 0275.</summary>
    public bool LatenessDeductionEnabled { get; set; } = true;

    /// <summary>تفعيل خصم الغياب لهذه السياسة (0276 — كان في القاعدة الواحدة).</summary>
    public bool AbsenceDeductionEnabled { get; set; } = true;

    /// <summary>'gross' (الراتب الإجمالي) أو 'insurable' (الراتب التأميني) — 0276.</summary>
    public string AbsenceBasis { get; set; } = PayrollAttendanceBases.Gross;

    /// <summary>معامل أجر ساعة الإضافي لهذه السياسة (0276).</summary>
    public decimal OvertimeMultiplier { get; set; } = 1m;

    /// <summary>'calendar' (أيام تقويمية) أو 'working_days' (أيام عمل) — 0276.</summary>
    public string ProrationMethod { get; set; } = PayrollProrationMethods.Calendar;

    /// <summary>أيام عطلة نهاية الأسبوع لهذه السياسة (أسماء إنجليزية مفصولة بفاصلة) — 0276.</summary>
    public string? WeekendDays { get; set; } = "Friday,Saturday";

    // -- المرحلة 1 (0286): افتراضياتها تحفظ السلوك القائم حتى تُفعَّل من الشاشة --
    /// <summary>أساس خصم اليوم: period_days أو fixed_divisor — 0286.</summary>
    public string DayDeductionBasis { get; set; } = PayrollDayDeductionBases.PeriodDays;
    /// <summary>المقسوم الثابت لخصم اليوم (مثال 30) — 0286.</summary>
    public decimal? DayDeductionDivisor { get; set; }
    /// <summary>استكمال البصمة الناقصة بساعات الموظف القياسية — 0286.</summary>
    public bool IncompletePunchEnabled { get; set; }
    /// <summary>حد وقت اعتبار البصمة الواحدة دخولاً/خروجاً (HH:mm)؛ null = نمط الموظف/الوردية — 0286.</summary>
    public string? IncompleteThresholdTime { get; set; }
    /// <summary>تطبيق قواعد الحضور داخل دورة المرتبات على فترة المتغيرات كلها — 0286.</summary>
    public bool ApplyRulesInCycle { get; set; }
    /// <summary>التأخير بوقت الوصول مقابل الحضور المعياري للفرع — 0286.</summary>
    public bool LatenessByArrivalEnabled { get; set; }
    /// <summary>حد ساعات الإضافي لبدء الشريحة الثانية؛ null = بلا شريحة — 0286.</summary>
    public decimal? OvertimeTier2ThresholdHours { get; set; }
    /// <summary>معامل الشريحة الثانية للإضافي — 0286.</summary>
    public decimal? OvertimeTier2Multiplier { get; set; }
    /// <summary>عدّاد أيام الراحة في الفترة التي لا تُحسب غياباً (0 = معطّل) — 0286.</summary>
    public int RestDayAllowance { get; set; }
    /// <summary>نشط بلا حضور طوال الفترة: off/warning/blocking — 0286.</summary>
    public string NoAttendanceAlertMode { get; set; } = PayrollNoAttendanceAlertModes.Off;
    /// <summary>إجازة مدفوعة معتمدة تمسح غياب صف اليومية — 0286.</summary>
    public bool PaidLeaveClearsAbsence { get; set; }

    public bool IsActive { get; set; } = true;
    public int Version { get; set; }

    /// <summary>دقائق الوردية المجدولة (ناقص الراحة) مع دعم الوردية الليلية.</summary>
    public int ScheduledMinutes
    {
        get
        {
            if (!TimeOnly.TryParse(StartTime, out var start) || !TimeOnly.TryParse(EndTime, out var end))
                return 0;
            var startMinutes = start.Hour * 60 + start.Minute;
            var endMinutes = end.Hour * 60 + end.Minute;
            var minutes = endMinutes - startMinutes;
            if (minutes <= 0) minutes += 24 * 60;
            return Math.Max(0, minutes - Math.Max(0, BreakMinutes));
        }
    }
}

/// <summary>إسناد وردية لموظف بفترة سريان.</summary>
public sealed class AttendanceShiftAssignment
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid ShiftId { get; set; }
    public string? ShiftCode { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
}

/// <summary>دقائق الدوام المجدولة لموظف في يوم من شاشة مواعيد الموظفين (appointments) — 0272.</summary>
public sealed record EmployeeAppointmentMinutes(DateOnly WorkDate, int Minutes);

/// <summary>
/// تحويل سياسة الوردية (attendance_shifts) إلى قاعدة الحضور المحسوبة (0276):
/// القاعدة الواحدة payroll_attendance_settings أُلغيت، وكل الأسعار والتقويم صارت على
/// الوردية. ساعات يوم العمل تُشتق من دقائق الوردية المجدولة (ناقص الراحة) ÷ 60،
/// وبلا إسناد وردية للموظف تُستعمل القيم الافتراضية (8 ساعات) بدل الفشل الصامت.
/// </summary>
public static class PayrollShiftPolicies
{
    public const decimal DefaultHoursPerDay = 8m;

    public static PayrollAttendanceSettings ResolveSettings(AttendanceShift? shift)
    {
        if (shift is null)
            return new PayrollAttendanceSettings { HoursPerDay = DefaultHoursPerDay };

        var hoursPerDay = shift.ScheduledMinutes > 0
            ? decimal.Round(shift.ScheduledMinutes / 60m, 2)
            : 0m;
        return new PayrollAttendanceSettings
        {
            AbsenceDeductionEnabled = shift.AbsenceDeductionEnabled,
            AbsenceBasis = PayrollAttendanceBases.Normalize(shift.AbsenceBasis),
            HoursPerDay = hoursPerDay,
            OvertimeMultiplier = Math.Clamp(shift.OvertimeMultiplier, 0m, 10m),
            ProrationMethod = PayrollProrationMethods.Normalize(shift.ProrationMethod),
            WeekendDays = shift.WeekendDays,
            DayDeductionBasis = PayrollDayDeductionBases.Normalize(shift.DayDeductionBasis),
            DayDeductionDivisor = shift.DayDeductionDivisor,
            IncompletePunchEnabled = shift.IncompletePunchEnabled,
            IncompleteThresholdTime = TimeOnly.TryParse(shift.IncompleteThresholdTime, out var threshold)
                ? threshold : null,
            ApplyRulesInCycle = shift.ApplyRulesInCycle,
            LatenessByArrivalEnabled = shift.LatenessByArrivalEnabled,
            OvertimeTier2ThresholdHours = shift.OvertimeTier2ThresholdHours,
            OvertimeTier2Multiplier = shift.OvertimeTier2Multiplier is { } tier2
                ? Math.Clamp(tier2, 0m, 10m) : null,
            RestDayAllowance = Math.Max(0, shift.RestDayAllowance),
            NoAttendanceAlertMode = PayrollNoAttendanceAlertModes.Normalize(shift.NoAttendanceAlertMode),
            PaidLeaveClearsAbsence = shift.PaidLeaveClearsAbsence
        };
    }
}

/// <summary>نتيجة تطبيق قاعدة الوردية على يوم حضور واحد.</summary>
public sealed class ShiftDayEvaluation
{
    public Guid EmployeeId { get; init; }
    public DateOnly WorkDate { get; init; }
    public Guid? ShiftId { get; init; }
    public string? ShiftCode { get; init; }
    public int ScheduledMinutes { get; init; }
    /// <summary>الجزء المتأخر من اليوم (0295) — مفصول عن <see cref="AbsenceHours"/>.</summary>
    public decimal LateHours { get; init; }
    public int WorkedMinutes { get; init; }
    public decimal AbsenceHours { get; init; }
    public decimal OvertimeHours { get; init; }
    /// <summary>ساعات حضور يوم العطلة المحتسبة إضافياً (قاعدة الوردية) — 0275.</summary>
    public decimal WeekendOvertimeHours { get; init; }
    /// <summary>معامل ساعات العطلة المطبَّق لحظة التطبيق — 0275.</summary>
    public decimal WeekendOvertimeMultiplier { get; init; } = 1m;
    /// <summary>وردية اليوم مفعّلة للتطبيق داخل دورة المرتبات (0286).</summary>
    public bool ApplyRulesInCycle { get; init; }
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}
