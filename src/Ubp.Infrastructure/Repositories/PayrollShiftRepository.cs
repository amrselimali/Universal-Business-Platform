using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IPayrollShiftRepository
{
    Task<IReadOnlyList<AttendanceShift>> ListAsync(CancellationToken ct = default);
    Task<Guid> UpsertAsync(AttendanceShift shift, CancellationToken ct = default);
    Task<IReadOnlyList<AttendanceShiftAssignment>> ListAssignmentsAsync(Guid? employeeId,
        CancellationToken ct = default);
    Task<Guid> AssignAsync(AttendanceShiftAssignment assignment, CancellationToken ct = default);
    Task<AttendanceShiftAssignment?> GetAssignmentAsync(Guid employeeId, DateOnly date,
        CancellationToken ct = default);
    /// <summary>
    /// دقائق الدوام المجدولة لكل يوم من شاشة مواعيد الموظفين (appointments) — 0272.
    /// تُستثنى المواعيد الملغاة والإجازات وغير النشطة، ويُنسب الموعد ليوم بدايته (UTC).
    /// </summary>
    Task<IReadOnlyList<EmployeeAppointmentMinutes>> ListAppointmentMinutesAsync(Guid employeeId,
        DateOnly from, DateOnly to, CancellationToken ct = default);
    /// <summary>الحضور المعياري لكل فرع (0286) — فروع بلا صف تظهر بلا وقت معياري.</summary>
    Task<IReadOnlyList<BranchAttendanceStandard>> ListBranchStandardsAsync(
        CancellationToken ct = default);
    /// <summary>حفظ الحضور المعياري لفرع (وقت فارغ = إلغاء المعياري) — 0286.</summary>
    Task UpsertBranchStandardAsync(Guid branchId, string? standardArrivalTime, Guid? userId,
        CancellationToken ct = default);
    /// <summary>فرع الموظف وسماح تأخيره الخاص (0286) لحساب التأخير بوقت الوصول.</summary>
    Task<(Guid? BranchId, int? LatenessGraceMinutes)> GetEmployeeArrivalContextAsync(
        Guid employeeId, CancellationToken ct = default);
}

/// <summary>الورديات وإسنادها للموظفين بفترات سريان — على الجداول الجديدة 0208.</summary>
public sealed partial class PayrollShiftRepository : IPayrollShiftRepository
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;

    public PayrollShiftRepository(IDbConnectionFactory factory, SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    public async Task<IReadOnlyList<AttendanceShift>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AttendanceShift>(new CommandDefinition("""
            SELECT id AS Id, company_id AS CompanyId, branch_id AS BranchId, code AS Code,
                   name_ar AS NameAr, to_char(start_time, 'HH24:MI') AS StartTime,
                   to_char(end_time, 'HH24:MI') AS EndTime, crosses_midnight AS CrossesMidnight,
                   break_minutes AS BreakMinutes, grace_minutes AS GraceMinutes,
                   overtime_after_minutes AS OvertimeAfterMinutes,
                   late_basis AS LateBasis, overtime_basis AS OvertimeBasis,
                   weekend_as_overtime AS WeekendAsOvertime,
                   weekend_multiplier_mode AS WeekendMultiplierMode,
                   overtime_enabled AS OvertimeEnabled,
                   lateness_deduction_enabled AS LatenessDeductionEnabled,
                   absence_enabled AS AbsenceDeductionEnabled, absence_basis AS AbsenceBasis,
                   overtime_multiplier AS OvertimeMultiplier,
                   proration_method AS ProrationMethod, weekend_days AS WeekendDays,
                   day_deduction_basis AS DayDeductionBasis,
                   day_deduction_divisor AS DayDeductionDivisor,
                   incomplete_punch_enabled AS IncompletePunchEnabled,
                   to_char(incomplete_threshold_time, 'HH24:MI') AS IncompleteThresholdTime,
                   apply_rules_in_cycle AS ApplyRulesInCycle,
                   lateness_by_arrival_enabled AS LatenessByArrivalEnabled,
                   overtime_tier2_threshold_hours AS OvertimeTier2ThresholdHours,
                   overtime_tier2_multiplier AS OvertimeTier2Multiplier,
                   rest_day_allowance AS RestDayAllowance,
                   no_attendance_alert_mode AS NoAttendanceAlertMode,
                   paid_leave_clears_absence AS PaidLeaveClearsAbsence,
                   is_active AS IsActive, version AS Version
            FROM attendance_shifts
            ORDER BY code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// حفظ الوردية: إن كان <see cref="AttendanceShift.Id"/> موجوداً فهو **تعديل** لوردية قائمة
    /// (تحديث بالمُعرِّف حتى يتغيّر الكود بأمان)، وإلا فهو إنشاء جديد.
    /// </summary>
    public async Task<Guid> UpsertAsync(AttendanceShift shift, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(shift.Code) || string.IsNullOrWhiteSpace(shift.NameAr))
            throw new ArgumentException("كود الوردية واسمها مطلوبان.", nameof(shift));
        if (!TimeOnly.TryParse(shift.StartTime, out var start) || !TimeOnly.TryParse(shift.EndTime, out var end))
            throw new ArgumentException("وقت الوردية يجب أن يكون بصيغة HH:mm.", nameof(shift));
        if (shift.BreakMinutes < 0 || shift.GraceMinutes < 0 || shift.OvertimeAfterMinutes < 0)
            throw new ArgumentException("دقائق الراحة/السماح/الإضافي لا تكون سالبة.", nameof(shift));

        var isEdit = shift.Id != Guid.Empty;
        var id = isEdit ? shift.Id : Guid.NewGuid();
        await using var connection = await _factory.OpenAsync(ct);

        // كود الوردية لا يتكرر: القيد الفريد (company_id, code) لا يحمي عند company_id = NULL،
        // لذلك يُفحص صراحةً قبل الكتابة (مع استثناء الوردية نفسها عند التعديل).
        var duplicate = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM attendance_shifts
            WHERE code = @Code AND (company_id IS NOT DISTINCT FROM @CompanyId) AND id <> @Id
            LIMIT 1
            """, new { shift.Code, shift.CompanyId, Id = id }, cancellationToken: ct));
        if (duplicate is not null)
            throw new ArgumentException(
                $"كود الوردية «{shift.Code}» مستخدم بالفعل في وردية أخرى — اختر كوداً مختلفاً أو عدِّل الوردية القائمة.",
                nameof(shift));

        if (isEdit)
        {
            var updated = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                UPDATE attendance_shifts SET
                    code = @Code, name_ar = @NameAr, start_time = @Start, end_time = @End,
                    crosses_midnight = @CrossesMidnight, break_minutes = @BreakMinutes,
                    grace_minutes = @GraceMinutes, overtime_after_minutes = @OvertimeAfterMinutes,
                    late_basis = @LateBasis, overtime_basis = @OvertimeBasis,
                    weekend_as_overtime = @WeekendAsOvertime,
                    weekend_multiplier_mode = @WeekendMultiplierMode,
                    overtime_enabled = @OvertimeEnabled,
                    lateness_deduction_enabled = @LatenessDeductionEnabled,
                    absence_enabled = @AbsenceDeductionEnabled, absence_basis = @AbsenceBasis,
                    overtime_multiplier = @OvertimeMultiplier,
                    proration_method = @ProrationMethod, weekend_days = @WeekendDays,
                    day_deduction_basis = @DayDeductionBasis,
                    day_deduction_divisor = @DayDeductionDivisor,
                    incomplete_punch_enabled = @IncompletePunchEnabled,
                    incomplete_threshold_time = @IncompleteThreshold,
                    apply_rules_in_cycle = @ApplyRulesInCycle,
                    lateness_by_arrival_enabled = @LatenessByArrivalEnabled,
                    overtime_tier2_threshold_hours = @OvertimeTier2ThresholdHours,
                    overtime_tier2_multiplier = @OvertimeTier2Multiplier,
                    rest_day_allowance = @RestDayAllowance,
                    no_attendance_alert_mode = @NoAttendanceAlertMode,
                    paid_leave_clears_absence = @PaidLeaveClearsAbsence,
                    is_active = @IsActive, version = version + 1
                WHERE id = @Id
                RETURNING id
                """, new
            {
                Id = id, shift.Code, shift.NameAr, Start = start, End = end,
                shift.CrossesMidnight, shift.BreakMinutes, shift.GraceMinutes,
                shift.OvertimeAfterMinutes,
                LateBasis = AttendanceShiftBases.Normalize(shift.LateBasis),
                OvertimeBasis = AttendanceShiftBases.Normalize(shift.OvertimeBasis),
                shift.WeekendAsOvertime,
                WeekendMultiplierMode = PayrollWeekendMultiplierModes.Normalize(shift.WeekendMultiplierMode),
                shift.OvertimeEnabled, shift.LatenessDeductionEnabled,
                shift.AbsenceDeductionEnabled,
                AbsenceBasis = PayrollAttendanceBases.Normalize(shift.AbsenceBasis),
                shift.OvertimeMultiplier,
                ProrationMethod = PayrollProrationMethods.Normalize(shift.ProrationMethod),
                WeekendDays = NormalizeWeekendDays(shift.WeekendDays),
                DayDeductionBasis = PayrollDayDeductionBases.Normalize(shift.DayDeductionBasis),
                shift.DayDeductionDivisor, shift.IncompletePunchEnabled,
                IncompleteThreshold = ParseTimeOrNull(shift.IncompleteThresholdTime),
                shift.ApplyRulesInCycle, shift.LatenessByArrivalEnabled,
                shift.OvertimeTier2ThresholdHours, shift.OvertimeTier2Multiplier,
                RestDayAllowance = Math.Max(0, shift.RestDayAllowance),
                NoAttendanceAlertMode = PayrollNoAttendanceAlertModes.Normalize(
                    shift.NoAttendanceAlertMode),
                shift.PaidLeaveClearsAbsence,
                shift.IsActive
            }, cancellationToken: ct));
            if (updated is null)
                throw new ArgumentException("الوردية غير موجودة — حدِّث القائمة ثم أعد المحاولة.", nameof(shift));
            return updated.Value;
        }

        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO attendance_shifts
                (id, company_id, branch_id, code, name_ar, start_time, end_time, crosses_midnight,
                 break_minutes, grace_minutes, overtime_after_minutes, late_basis, overtime_basis,
                 weekend_as_overtime, weekend_multiplier_mode, overtime_enabled,
                 lateness_deduction_enabled, absence_enabled, absence_basis, overtime_multiplier,
                 proration_method, weekend_days, day_deduction_basis, day_deduction_divisor,
                 incomplete_punch_enabled, incomplete_threshold_time, apply_rules_in_cycle,
                 lateness_by_arrival_enabled, overtime_tier2_threshold_hours,
                 overtime_tier2_multiplier, rest_day_allowance, no_attendance_alert_mode,
                 paid_leave_clears_absence, is_active)
            VALUES (@Id, @CompanyId, @BranchId, @Code, @NameAr, @Start, @End, @CrossesMidnight,
                    @BreakMinutes, @GraceMinutes, @OvertimeAfterMinutes, @LateBasis, @OvertimeBasis,
                    @WeekendAsOvertime, @WeekendMultiplierMode, @OvertimeEnabled,
                    @LatenessDeductionEnabled, @AbsenceDeductionEnabled, @AbsenceBasis,
                    @OvertimeMultiplier, @ProrationMethod, @WeekendDays, @DayDeductionBasis,
                    @DayDeductionDivisor, @IncompletePunchEnabled, @IncompleteThreshold,
                    @ApplyRulesInCycle, @LatenessByArrivalEnabled, @OvertimeTier2ThresholdHours,
                    @OvertimeTier2Multiplier, @RestDayAllowance, @NoAttendanceAlertMode,
                    @PaidLeaveClearsAbsence, @IsActive)
            ON CONFLICT (company_id, code) DO UPDATE SET
                name_ar = EXCLUDED.name_ar, start_time = EXCLUDED.start_time,
                end_time = EXCLUDED.end_time, crosses_midnight = EXCLUDED.crosses_midnight,
                break_minutes = EXCLUDED.break_minutes, grace_minutes = EXCLUDED.grace_minutes,
                overtime_after_minutes = EXCLUDED.overtime_after_minutes,
                late_basis = EXCLUDED.late_basis, overtime_basis = EXCLUDED.overtime_basis,
                weekend_as_overtime = EXCLUDED.weekend_as_overtime,
                weekend_multiplier_mode = EXCLUDED.weekend_multiplier_mode,
                overtime_enabled = EXCLUDED.overtime_enabled,
                lateness_deduction_enabled = EXCLUDED.lateness_deduction_enabled,
                absence_enabled = EXCLUDED.absence_enabled, absence_basis = EXCLUDED.absence_basis,
                overtime_multiplier = EXCLUDED.overtime_multiplier,
                proration_method = EXCLUDED.proration_method, weekend_days = EXCLUDED.weekend_days,
                day_deduction_basis = EXCLUDED.day_deduction_basis,
                day_deduction_divisor = EXCLUDED.day_deduction_divisor,
                incomplete_punch_enabled = EXCLUDED.incomplete_punch_enabled,
                incomplete_threshold_time = EXCLUDED.incomplete_threshold_time,
                apply_rules_in_cycle = EXCLUDED.apply_rules_in_cycle,
                lateness_by_arrival_enabled = EXCLUDED.lateness_by_arrival_enabled,
                overtime_tier2_threshold_hours = EXCLUDED.overtime_tier2_threshold_hours,
                overtime_tier2_multiplier = EXCLUDED.overtime_tier2_multiplier,
                rest_day_allowance = EXCLUDED.rest_day_allowance,
                no_attendance_alert_mode = EXCLUDED.no_attendance_alert_mode,
                paid_leave_clears_absence = EXCLUDED.paid_leave_clears_absence,
                is_active = EXCLUDED.is_active, version = attendance_shifts.version + 1
            RETURNING id
            """, new
        {
            Id = id, shift.CompanyId, shift.BranchId,
            shift.Code, shift.NameAr, Start = start, End = end, shift.CrossesMidnight,
            shift.BreakMinutes, shift.GraceMinutes, shift.OvertimeAfterMinutes,
            LateBasis = AttendanceShiftBases.Normalize(shift.LateBasis),
            OvertimeBasis = AttendanceShiftBases.Normalize(shift.OvertimeBasis),
            shift.WeekendAsOvertime,
            WeekendMultiplierMode = PayrollWeekendMultiplierModes.Normalize(shift.WeekendMultiplierMode),
            shift.OvertimeEnabled, shift.LatenessDeductionEnabled,
            shift.AbsenceDeductionEnabled,
            AbsenceBasis = PayrollAttendanceBases.Normalize(shift.AbsenceBasis),
            shift.OvertimeMultiplier,
            ProrationMethod = PayrollProrationMethods.Normalize(shift.ProrationMethod),
            WeekendDays = NormalizeWeekendDays(shift.WeekendDays),
            DayDeductionBasis = PayrollDayDeductionBases.Normalize(shift.DayDeductionBasis),
            shift.DayDeductionDivisor, shift.IncompletePunchEnabled,
            IncompleteThreshold = ParseTimeOrNull(shift.IncompleteThresholdTime),
            shift.ApplyRulesInCycle, shift.LatenessByArrivalEnabled,
            shift.OvertimeTier2ThresholdHours, shift.OvertimeTier2Multiplier,
            RestDayAllowance = Math.Max(0, shift.RestDayAllowance),
            NoAttendanceAlertMode = PayrollNoAttendanceAlertModes.Normalize(
                shift.NoAttendanceAlertMode),
            shift.PaidLeaveClearsAbsence,
            shift.IsActive
        }, cancellationToken: ct));
    }

    /// <summary>توحيد أيام العطلة إلى الصيغة القانونية (\"Friday,Saturday\")، أو null إن لم تُضبط.</summary>
    private static string? NormalizeWeekendDays(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : PayrollWeekendDays.Format(PayrollWeekendDays.Parse(value));

    /// <summary>
    /// دقائق مواعيد الموظف لكل يوم (شاشة مواعيد الموظفين) — تُستثنى الإجازات والملغاة
    /// وغير النشطة، ويُنسب الموعد ليوم بدايته UTC (الموعد الليلي يبقى يوماً واحداً كما في
    /// الوردية الليلية) — 0272.
    /// </summary>
    public async Task<IReadOnlyList<EmployeeAppointmentMinutes>> ListAppointmentMinutesAsync(
        Guid employeeId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<EmployeeAppointmentMinutes>(new CommandDefinition("""
            SELECT (a.starts_at AT TIME ZONE 'UTC')::date AS WorkDate,
                   ROUND(SUM(EXTRACT(EPOCH FROM (a.ends_at - a.starts_at)) / 60.0))::int AS Minutes
            FROM appointments a
            WHERE a.employee_id = @employeeId
              AND a.is_active
              AND NOT a.is_leave
              AND a.status <> 'cancelled'
              AND (a.starts_at AT TIME ZONE 'UTC')::date BETWEEN @from AND @to
            GROUP BY 1
            ORDER BY 1
            """, new { employeeId, from, to }, cancellationToken: ct));
        return rows.ToList();
    }

    private static TimeOnly? ParseTimeOrNull(string? value) =>
        TimeOnly.TryParse(value, out var time) ? time : null;

}
