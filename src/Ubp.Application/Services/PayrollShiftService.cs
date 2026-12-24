using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// الورديات: تعريف الوردية وإسنادها وتطبيق قواعدها على اليوميات (بند 11.2).
/// الوردية الليلية الممتدة بين يومين تُحسب ليوم واحد عبر دقائق مجدولة تتجاوز 24 ساعة عند الحاجة.
/// </summary>
public sealed partial class PayrollShiftService
{
    private readonly IPayrollShiftRepository _shifts;
    private readonly IPayrollOperationsRepository _operations;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;

    public PayrollShiftService(IPayrollShiftRepository shifts, IPayrollOperationsRepository operations,
        PermissionService permissions, PayrollAuditWriter audit)
    {
        _shifts = shifts;
        _operations = operations;
        _permissions = permissions;
        _audit = audit;
    }

    public Task<IReadOnlyList<AttendanceShift>> ListAsync(CancellationToken ct = default) =>
        _shifts.ListAsync(ct);

    public Task<IReadOnlyList<AttendanceShiftAssignment>> ListAssignmentsAsync(Guid? employeeId,
        CancellationToken ct = default) => _shifts.ListAssignmentsAsync(employeeId, ct);

    public async Task<Guid> UpsertAsync(AttendanceShift shift, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Edit, ct);
        var id = await _shifts.UpsertAsync(shift, ct);
        await _audit.WriteAsync(actor, "attendance_shifts", id.ToString(), "UPDATE", null,
            new { shift.Code, shift.StartTime, shift.EndTime, shift.CrossesMidnight }, ct);
        return id;
    }

    public async Task<Guid> AssignAsync(AttendanceShiftAssignment assignment, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Edit, ct);
        var id = await _shifts.AssignAsync(assignment, ct);
        await _audit.WriteAsync(actor, "attendance_shift_assignments", id.ToString(), "UPDATE", null,
            new { assignment.EmployeeId, assignment.ShiftId, assignment.EffectiveFrom }, ct);
        return id;
    }

    /// <summary>قاعدة الوردية: الغياب نقص عن المجدول بعد السماح، والإضافي زيادة بعد بداية الإضافي.</summary>
    public static (decimal AbsenceHours, decimal OvertimeHours) Compute(int scheduledMinutes,
        int workedMinutes, int graceMinutes, int overtimeAfterMinutes) =>
        Compute(scheduledMinutes, scheduledMinutes, workedMinutes, graceMinutes, overtimeAfterMinutes);

    /// <summary>
    /// قاعدة الوردية باحتساب مستقل: **الغياب** يُقارن بمجدول أساس التأخير، و**الإضافي**
    /// يُقارن بمجدول أساس الإضافي — فأساسان مختلفان لا يتداخلان (0273).
    /// مجدول صفر في أحدهما يلغي احتساب ذلك الجزء فقط (يوم إجازة/بلا مواعيد مثلاً).
    /// </summary>
    public static (decimal AbsenceHours, decimal OvertimeHours) Compute(int lateScheduledMinutes,
        int overtimeScheduledMinutes, int workedMinutes, int graceMinutes, int overtimeAfterMinutes)
    {
        var worked = Math.Max(0, workedMinutes);
        var shortage = lateScheduledMinutes <= 0
            ? 0
            : Math.Max(0, lateScheduledMinutes - Math.Max(0, graceMinutes) - worked);
        var overtime = overtimeScheduledMinutes <= 0
            ? 0
            : Math.Max(0, worked - overtimeScheduledMinutes - Math.Max(0, overtimeAfterMinutes));
        return (decimal.Round(shortage / 60m, 2), decimal.Round(overtime / 60m, 2));
    }

    private async Task EnsureAsync(ActorContext actor, string action, CancellationToken ct)
    {
        if (await _permissions.HasAsync(actor, ScreenCodes.PayrollAttendance, action, ct)) return;
        throw new ForbiddenException();
    }

    /// <summary>
    /// مجدول **التأخير/الغياب** لليوم: توقيت الوردية (بداية/نهاية − راحة) أو دقائق
    /// مواعيد الموظف حسب أساس التأخير المضبوط على الوردية — 0273.
    /// </summary>
    public static int ResolveLateMinutes(AttendanceShift shift, int appointmentMinutes) =>
        AttendanceShiftBases.UsesAppointments(shift.LateBasis)
            ? Math.Max(0, appointmentMinutes)
            : shift.ScheduledMinutes;

    /// <summary>
    /// مجدول **الإضافي** لليوم: عدد ساعات الوردية أو نهاية مواعيد الموظف حسب أساس
    /// الإضافي المضبوط على الوردية — 0273.
    /// </summary>
    public static int ResolveOvertimeMinutes(AttendanceShift shift, int appointmentMinutes) =>
        AttendanceShiftBases.UsesAppointments(shift.OvertimeBasis)
            ? Math.Max(0, appointmentMinutes)
            : shift.ScheduledMinutes;

    public async Task<IReadOnlyList<ShiftDayEvaluation>> EvaluateAsync(Guid employeeId, DateOnly from,
        DateOnly to, CancellationToken ct = default)
    {
        var attendance = await _operations.ListAttendanceAsync(from, to, employeeId, ct);
        var allShifts = await _shifts.ListAsync(ct);
        var shifts = allShifts.ToDictionary(x => x.Id);
        // مواعيد الموظف تُقرأ مرة واحدة فقط عند وجود وردية تعتمد عليها في أي من الأساسين.
        var appointmentMinutes = allShifts.Any(s =>
                AttendanceShiftBases.UsesAppointments(s.LateBasis) ||
                AttendanceShiftBases.UsesAppointments(s.OvertimeBasis))
            ? (await _shifts.ListAppointmentMinutesAsync(employeeId, from, to, ct))
                .ToDictionary(x => x.WorkDate, x => x.Minutes)
            : new Dictionary<DateOnly, int>();
        // سياق الوصول (0286): فرع الموظف وسماحه الخاص والحضور المعياري لفرعه —
        // يُقرأ مرة واحدة فقط عند وجود وردية تفعّل التأخير بوقت الوصول أو سماح موظف.
        var (employeeBranchId, employeeGrace) =
            await _shifts.GetEmployeeArrivalContextAsync(employeeId, ct);
        TimeOnly? branchStandard = null;
        if (employeeBranchId is { } branchId && allShifts.Any(x => x.LatenessByArrivalEnabled))
        {
            var standard = (await _shifts.ListBranchStandardsAsync(ct))
                .FirstOrDefault(x => x.BranchId == branchId && x.IsActive);
            if (TimeOnly.TryParse(standard?.StandardArrivalTime, out var parsed))
                branchStandard = parsed;
        }
        // أيام الإجازة المدفوعة المعتمدة (0286) — تُقرأ فقط عند تفعيل مسح الغياب.
        var paidLeaveDates = allShifts.Any(x => x.PaidLeaveClearsAbsence)
            ? PayrollAttendancePhase1Rules.LeaveDateSets(
                await _operations.ListLeavesAsync(from, to, employeeId, ct), from, to).Paid
            : new HashSet<DateOnly>();
        // أيام العطلة ومعامل الإضافة من الوردية نفسها (0276) — لا قاعدة عامة.
        var results = new List<ShiftDayEvaluation>();

        foreach (var day in attendance)
        {
            var assignment = await _shifts.GetAssignmentAsync(employeeId, day.WorkDate, ct);
            if (assignment is null || !shifts.TryGetValue(assignment.ShiftId, out var shift))
            {
                results.Add(new ShiftDayEvaluation
                {
                    EmployeeId = employeeId, WorkDate = day.WorkDate,
                    WorkedMinutes = (int)decimal.Round(day.WorkedHours * 60),
                    Notes = new[] { "PAYROLL_SHIFT_NOT_ASSIGNED" }
                });
                continue;
            }

            var workedMinutes = (int)decimal.Round(day.WorkedHours * 60);
            var appointment = appointmentMinutes.TryGetValue(day.WorkDate, out var minutes) ? minutes : 0;
            var lateScheduled = ResolveLateMinutes(shift, appointment);
            var overtimeScheduled = ResolveOvertimeMinutes(shift, appointment);
            // سماح تأخير الموظف الخاص (0286) يغلب سماح الوردية إن ضُبط في ملفه.
            var graceMinutes = employeeGrace ?? shift.GraceMinutes;
            var (mergedHours, overtimeHours) = Compute(lateScheduled, overtimeScheduled, workedMinutes,
                graceMinutes, shift.OvertimeAfterMinutes);
            // التأخير بوقت الوصول (0286): وصول بعد الحضور المعياري للفرع يُخصم
            // حتى لو عوّض الموظف الساعات لاحقاً — الأكبر من نقص الساعات والتأخير
            // (لا مجموعهما فلا خصم مضاعف).
            var lateHours = 0m;
            if (shift.LatenessByArrivalEnabled && branchStandard is { } standardArrival
                && day.CheckIn is { } checkIn)
            {
                var arrivalLate = decimal.Round(PayrollArrivalLateness.LateMinutes(
                    checkIn, standardArrival, graceMinutes, lateScheduled) / 60m, 2);
                mergedHours = Math.Max(mergedHours, arrivalLate);
                lateHours = Math.Min(mergedHours, arrivalLate);
            }

            // قواعد الوردية (0275/0276): حضور العطلة إضافي، والمفتاحان، ومعامل العطلة.
            var weekendDays = PayrollWeekendDays.Parse(shift.WeekendDays);
            var weekend = (weekendDays.Count > 0 ? weekendDays : PayrollWeekendDays.Default).ToHashSet();
            var weekendMultiplier = PayrollWeekendMultiplierModes.Resolve(
                shift.WeekendMultiplierMode, shift.OvertimeMultiplier);
            var weekendOvertimeHours = 0m;
            if (shift.WeekendAsOvertime && weekend.Contains(day.WorkDate.DayOfWeek))
            {
                // حضور العطلة كله إضافي عطلة مرة واحدة: الإضافي العادي
                // المحسوب فوق الوردية داخل فيه أصلاً فلا يُضاف ثانية.
                weekendOvertimeHours = Math.Max(0, day.WorkedHours);
                overtimeHours = 0m;
                mergedHours = 0m;
                lateHours = 0m;
            }
            if (!shift.OvertimeEnabled) { overtimeHours = 0m; weekendOvertimeHours = 0m; }
            // إجازة مدفوعة معتمدة تمسح غياب صف اليومية (0286) عند تفعيلها.
            if (shift.PaidLeaveClearsAbsence && paidLeaveDates.Contains(day.WorkDate))
            {
                mergedHours = 0m;
                lateHours = 0m;
            }
            // (0295) فصل التأخير عن الغياب: الجزء المتأخر في late_hours والباقي غياب
            // صافي، ومجموعهما هو الرقم المدمج القديم بالحرف. مفتاح «خصم التأخيرات»
            // لم يعد يصفّر ساعات الغياب؛ يتحكم في تسعير بند التأخير في PayrollInputsBuilder.
            var absenceHours = Math.Max(0m, mergedHours - lateHours);

            results.Add(new ShiftDayEvaluation
            {
                EmployeeId = employeeId, WorkDate = day.WorkDate, ShiftId = shift.Id,
                ShiftCode = shift.Code, ScheduledMinutes = lateScheduled,
                WorkedMinutes = workedMinutes, AbsenceHours = absenceHours,
                LateHours = lateHours,
                OvertimeHours = overtimeHours, WeekendOvertimeHours = weekendOvertimeHours,
                WeekendOvertimeMultiplier = weekendMultiplier,
                ApplyRulesInCycle = shift.ApplyRulesInCycle
            });
        }
        return results;
    }

    /// <summary>يطبّق نتيجة الوردية على يوميات الحضور (غياب/إضافي) مع الحفاظ على الساعات المسجلة.
    /// المسار الصحيح لتسجيل الغياب: صف يومية موجود يُملأ بـ AbsenceHours هنا؛
    /// يوم بلا صف يومية لا يُنشأ له صف ولا يُعامل غياباً. إجازة مدفوعة معتمدة
    /// تمسح غياب اليومية فقط عند تفعيلها في سياسة الوردية (0286).</summary>
    public async Task<int> ApplyAsync(Guid employeeId, DateOnly from, DateOnly to, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Edit, ct);
        var applied = await ApplyCoreAsync(employeeId, from, to, onlyCycleEnabled: false, ct);
        if (applied > 0)
            await _audit.WriteAsync(actor, "attendance_daily", employeeId.ToString(), "UPDATE", null,
                new { from, to, applied }, ct);
        return applied;
    }

    /// <summary>
    /// تطبيق قواعد الحضور داخل دورة المرتبات (0286): كل الموظفين دفعة واحدة على
    /// فترة المتغيرات كلها قبل الحساب، لكن فقط لمن ورديته مفعّلة «التطبيق داخل
    /// الدورة» — بلا تفعيل لا يُكتب شيء ويبقى التطبيق اليدوي كما كان. صلاحية
    /// حساب الدورة فُحصت في خدمة الحساب؛ هنا عملية نظام داخل الدورة.
    /// </summary>
    public async Task<int> ApplyInCycleAsync(IReadOnlyCollection<Guid> employeeIds,
        DateOnly from, DateOnly to, ActorContext? actor, CancellationToken ct = default)
    {
        // بلا أي وردية مفعّلة لا عمل أصلاً — لا تقييم ولا كتابة.
        if (!(await _shifts.ListAsync(ct)).Any(shift => shift.ApplyRulesInCycle && shift.IsActive))
            return 0;
        var applied = 0;
        foreach (var employeeId in employeeIds.Distinct())
            applied += await ApplyCoreAsync(employeeId, from, to, onlyCycleEnabled: true, ct);
        if (applied > 0 && actor is not null)
            await _audit.WriteAsync(actor, "attendance_daily", "payroll_cycle", "UPDATE", null,
                new { from, to, applied, employees = employeeIds.Count }, ct);
        return applied;
    }

    private async Task<int> ApplyCoreAsync(Guid employeeId, DateOnly from, DateOnly to,
        bool onlyCycleEnabled, CancellationToken ct)
    {
        var attendance = await _operations.ListAttendanceAsync(from, to, employeeId, ct);
        var evaluations = await EvaluateAsync(employeeId, from, to, ct);
        var applied = 0;
        foreach (var evaluation in evaluations.Where(x => x.ShiftId is not null
                     && (!onlyCycleEnabled || x.ApplyRulesInCycle)))
        {
            var day = attendance.FirstOrDefault(x => x.WorkDate == evaluation.WorkDate);
            if (day is null || day.Status == "approved") continue; // المعتمد لا يُمسّ (0292)
            // دمج لا كتابة كاملة: الوردية تملك الإضافي/الغياب/العطلة؛
            // وقتا الدخول/الخروج (يدوي/بصمة) يُحفظان فلا يمسحهما تطبيق الوردية.
            await _operations.UpsertAttendanceAsync(new PayrollAttendanceDaily
            {
                Id = day.Id, EmployeeId = employeeId, WorkDate = evaluation.WorkDate,
                WorkedHours = day.WorkedHours, OvertimeHours = evaluation.OvertimeHours,
                AbsenceHours = evaluation.AbsenceHours, LateHours = evaluation.LateHours,
                Status = "processed",
                WeekendOvertimeHours = evaluation.WeekendOvertimeHours,
                WeekendOvertimeMultiplier = evaluation.WeekendOvertimeMultiplier,
                CheckIn = day.CheckIn, CheckOut = day.CheckOut
            }, ct);
            applied++;
        }
        return applied;
    }
}
