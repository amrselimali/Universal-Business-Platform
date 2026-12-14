using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// الورديات: تعريف الوردية وإسنادها وتطبيق قواعدها على اليوميات (بند 11.2).
/// الوردية الليلية الممتدة بين يومين تُحسب ليوم واحد عبر دقائق مجدولة تتجاوز 24 ساعة عند الحاجة.
/// </summary>
public sealed class PayrollShiftService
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
            var (absenceHours, overtimeHours) = Compute(lateScheduled, overtimeScheduled, workedMinutes,
                shift.GraceMinutes, shift.OvertimeAfterMinutes);

            // قواعد الوردية (0275/0276): حضور العطلة إضافي، والمفتاحان، ومعامل العطلة.
            var weekendDays = PayrollWeekendDays.Parse(shift.WeekendDays);
            var weekend = (weekendDays.Count > 0 ? weekendDays : PayrollWeekendDays.Default).ToHashSet();
            var weekendMultiplier = PayrollWeekendMultiplierModes.Resolve(
                shift.WeekendMultiplierMode, shift.OvertimeMultiplier);
            var weekendOvertimeHours = 0m;
            if (shift.WeekendAsOvertime && weekend.Contains(day.WorkDate.DayOfWeek))
            {
                weekendOvertimeHours = Math.Max(0, day.WorkedHours);
                absenceHours = 0m;
            }
            if (!shift.OvertimeEnabled) { overtimeHours = 0m; weekendOvertimeHours = 0m; }
            if (!shift.LatenessDeductionEnabled) absenceHours = 0m;

            results.Add(new ShiftDayEvaluation
            {
                EmployeeId = employeeId, WorkDate = day.WorkDate, ShiftId = shift.Id,
                ShiftCode = shift.Code, ScheduledMinutes = lateScheduled,
                WorkedMinutes = workedMinutes, AbsenceHours = absenceHours,
                OvertimeHours = overtimeHours, WeekendOvertimeHours = weekendOvertimeHours,
                WeekendOvertimeMultiplier = weekendMultiplier
            });
        }
        return results;
    }

    /// <summary>يطبّق نتيجة الوردية على يوميات الحضور (غياب/إضافي) مع الحفاظ على الساعات المسجلة.
    /// المسار الصحيح لتسجيل الغياب: صف يومية موجود يُملأ بـ AbsenceHours هنا؛
    /// يوم بلا صف يومية لا يُنشأ له صف ولا يُعامل غياباً، وإجازة معتمدة
    /// (leave_requests) لا تُحوَّل إلى صف يومية ولا أثر مالي لها تلقائياً —
    /// انظر قاعدة الغياب بلا سجل في PayrollInputsBuilder.BuildInputs.</summary>
    public async Task<int> ApplyAsync(Guid employeeId, DateOnly from, DateOnly to, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Edit, ct);
        var attendance = await _operations.ListAttendanceAsync(from, to, employeeId, ct);
        var evaluations = await EvaluateAsync(employeeId, from, to, ct);
        var applied = 0;

        foreach (var evaluation in evaluations.Where(x => x.ShiftId is not null))
        {
            var day = attendance.FirstOrDefault(x => x.WorkDate == evaluation.WorkDate);
            if (day is null) continue;
            // المرحلة 1 — دمج لا كتابة كاملة: الوردية تملك الإضافي/الغياب/العطلة؛
            // وقتا الدخول/الخروج (يدوي/بصمة) يُحفظان فلا يمسحهما تطبيق الوردية.
            await _operations.UpsertAttendanceAsync(new PayrollAttendanceDaily
            {
                Id = day.Id, EmployeeId = employeeId, WorkDate = evaluation.WorkDate,
                WorkedHours = day.WorkedHours, OvertimeHours = evaluation.OvertimeHours,
                AbsenceHours = evaluation.AbsenceHours, Status = "processed",
                WeekendOvertimeHours = evaluation.WeekendOvertimeHours,
                WeekendOvertimeMultiplier = evaluation.WeekendOvertimeMultiplier,
                CheckIn = day.CheckIn, CheckOut = day.CheckOut
            }, ct);
            applied++;
        }

        if (applied > 0)
            await _audit.WriteAsync(actor, "attendance_daily", employeeId.ToString(), "UPDATE", null,
                new { from, to, applied }, ct);
        return applied;
    }
}
