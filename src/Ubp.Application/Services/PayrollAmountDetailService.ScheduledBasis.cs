using Dapper;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// أساس مجدول كل يوم في تفصيل الغياب/الإضافي: الوردية المسندة السارية
/// ذلك اليوم باسمها ووقتيها ومدتها، أو مواعيد الموظف ومجموع دقائقها إن
/// كان أساس التأخير/الإضافي على المواعيد، مع السماح المطبق — فيظهر
/// لماذا المجدول 20 ساعة مثلاً بدل 8 دون سؤال أحد.
/// </summary>
public sealed partial class PayrollAmountDetailService
{
    private sealed class ScheduledDayRow
    {
        public string Code { get; set; } = "";
        public string NameAr { get; set; } = "";
        public string StartTime { get; set; } = "";
        public string EndTime { get; set; } = "";
        public bool CrossesMidnight { get; set; }
        public int BreakMinutes { get; set; }
        public int GraceMinutes { get; set; }
        public int OvertimeAfterMinutes { get; set; }
        public string LateBasis { get; set; } = AttendanceShiftBases.Shift;
        public string OvertimeBasis { get; set; } = AttendanceShiftBases.Shift;
        public DateOnly EffectiveFrom { get; set; }
        public DateOnly? EffectiveTo { get; set; }
    }

    private async Task<IReadOnlyDictionary<DateOnly, (string Ar, string En)>>
        LoadScheduledBasisAsync(System.Data.Common.DbConnection connection,
            Context context, bool overtime, CancellationToken ct)
    {
        var shifts = (await connection.QueryAsync<ScheduledDayRow>(
            new CommandDefinition("""
                SELECT s.code AS Code, s.name_ar AS NameAr,
                    to_char(s.start_time, 'HH24:MI') AS StartTime,
                    to_char(s.end_time, 'HH24:MI') AS EndTime,
                    s.crosses_midnight AS CrossesMidnight,
                    s.break_minutes AS BreakMinutes,
                    s.grace_minutes AS GraceMinutes,
                    s.overtime_after_minutes AS OvertimeAfterMinutes,
                    s.late_basis AS LateBasis, s.overtime_basis AS OvertimeBasis,
                    a.effective_from AS EffectiveFrom,
                    a.effective_to AS EffectiveTo
                FROM attendance_shift_assignments a
                JOIN attendance_shifts s ON s.id = a.shift_id
                WHERE a.employee_id = @EmployeeId AND a.is_active
                  AND a.effective_from <= @VariablesTo
                  AND (a.effective_to IS NULL OR a.effective_to >= @VariablesFrom)
                ORDER BY a.effective_from DESC
                """, context, cancellationToken: ct))).ToList();
        var appointments = (await connection.QueryAsync<(
            DateOnly WorkDate, int Minutes, int Windows)>(
            new CommandDefinition("""
                SELECT (a.starts_at AT TIME ZONE 'UTC')::date AS WorkDate,
                    ROUND(SUM(EXTRACT(EPOCH FROM (a.ends_at - a.starts_at))
                        / 60.0))::int AS Minutes,
                    COUNT(*)::int AS Windows
                FROM appointments a
                WHERE a.employee_id = @EmployeeId AND a.is_active
                  AND NOT a.is_leave AND a.status <> 'cancelled'
                  AND (a.starts_at AT TIME ZONE 'UTC')::date
                      BETWEEN @VariablesFrom AND @VariablesTo
                GROUP BY 1
                """, context, cancellationToken: ct)))
            .ToDictionary(x => x.WorkDate);
        var employeeGrace = await connection.ExecuteScalarAsync<int?>(
            new CommandDefinition("""
                SELECT lateness_grace_minutes FROM payroll_employee_profiles
                WHERE employee_id = @EmployeeId
                """, context, cancellationToken: ct));

        var result = new Dictionary<DateOnly, (string, string)>();
        for (var day = context.VariablesFrom; day <= context.VariablesTo;
             day = day.AddDays(1))
        {
            var shift = shifts.FirstOrDefault(s => s.EffectiveFrom <= day
                && (s.EffectiveTo is null || s.EffectiveTo >= day));
            if (shift is null)
            {
                result[day] = (" · أساس المجدول: لا وردية مسندة سارية هذا اليوم",
                    " · Scheduled basis: no assigned shift effective this day");
                continue;
            }
            var basis = overtime ? shift.OvertimeBasis : shift.LateBasis;
            var useAppointments = AttendanceShiftBases.UsesAppointments(basis);
            var shiftMinutes = ScheduledMinutes(shift);
            var appointment = appointments.TryGetValue(day, out var appt)
                ? appt : (WorkDate: day, Minutes: 0, Windows: 0);
            var scheduled = useAppointments ? appointment.Minutes : shiftMinutes;
            var grace = employeeGrace ?? shift.GraceMinutes;
            var name = string.IsNullOrWhiteSpace(shift.NameAr)
                ? shift.Code : $"{shift.NameAr} ({shift.Code})";
            var shiftTextAr = $"وردية {name} {shift.StartTime}–{shift.EndTime}"
                + (shift.CrossesMidnight ? " (تعبر منتصف الليل)" : "")
                + (shift.BreakMinutes > 0 ? $" − راحة {shift.BreakMinutes} د" : "")
                + $" = {N(shiftMinutes / 60m)} س";
            var shiftTextEn = $"shift {name} {shift.StartTime}–{shift.EndTime}"
                + (shift.CrossesMidnight ? " (crosses midnight)" : "")
                + (shift.BreakMinutes > 0 ? $" − break {shift.BreakMinutes} min" : "")
                + $" = {N(shiftMinutes / 60m)} h";
            var basisAr = useAppointments
                ? $"مواعيد الموظف هذا اليوم: {appointment.Windows} موعداً مجموعها "
                  + $"{appointment.Minutes} دقيقة ({N(appointment.Minutes / 60m)} س)"
                : "توقيت الوردية";
            var basisEn = useAppointments
                ? $"employee appointments this day: {appointment.Windows} "
                  + $"totalling {appointment.Minutes} min ({N(appointment.Minutes / 60m)} h)"
                : "shift timing";
            var allowanceAr = overtime
                ? $" · الإضافي بعد المجدول + {shift.OvertimeAfterMinutes} د"
                : $" · سماح {grace} د"
                  + (employeeGrace is not null ? " (من ملف الموظف)" : " (من الوردية)");
            var allowanceEn = overtime
                ? $" · overtime after scheduled + {shift.OvertimeAfterMinutes} min"
                : $" · grace {grace} min"
                  + (employeeGrace is not null ? " (employee file)" : " (shift)");
            result[day] = (
                $" · أساس المجدول: {shiftTextAr} · أساس {(overtime ? "الإضافي" : "التأخير/الغياب")}: "
                + $"{basisAr} · المجدول المطبق {N(scheduled / 60m)} س{allowanceAr}",
                $" · Scheduled basis: {shiftTextEn} · {(overtime ? "overtime" : "lateness/absence")} basis: "
                + $"{basisEn} · applied scheduled {N(scheduled / 60m)} h{allowanceEn}");
        }
        return result;
    }

    private static int ScheduledMinutes(ScheduledDayRow shift)
    {
        if (!TimeOnly.TryParse(shift.StartTime, out var start)
            || !TimeOnly.TryParse(shift.EndTime, out var end))
            return 0;
        var minutes = end.Hour * 60 + end.Minute - (start.Hour * 60 + start.Minute);
        if (minutes <= 0) minutes += 24 * 60;
        return Math.Max(0, minutes - Math.Max(0, shift.BreakMinutes));
    }
}
