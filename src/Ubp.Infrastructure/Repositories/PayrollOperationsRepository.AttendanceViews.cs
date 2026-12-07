using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// جزء من PayrollOperationsRepository — قراءات شاشة الحضور (0277): يوميات الحضور للعرض
/// (الموظف والفرع ووقتا الدخول/الخروج وساعات يوم عمله من ورديته) ودورات المرتبات
/// (فترة المرتب وفترة المتغيرات). تقسيم لسقف 300 سطر — بلا تغيير سلوك.
/// </summary>
public sealed partial class PayrollOperationsRepository
{
    /// <summary>
    /// يوميات الحضور للعرض (0277): الموظف وفرعه + وقتا الدخول/الخروج + الساعات،
    /// وساعات يوم عمل الموظف من سياسة ورديته السارية على يوم العمل (LEFT JOIN LATERAL)،
    /// مع فلترة الفرع والموظف والأيام.
    /// </summary>
    public async Task<IReadOnlyList<PayrollAttendanceDayRow>> ListAttendanceDaysAsync(
        DateOnly from, DateOnly to, Guid? branchId = null, Guid? employeeId = null,
        CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollAttendanceDayRow>(new CommandDefinition("""
            SELECT d.id AS Id, d.employee_id AS EmployeeId,
                e.code AS EmployeeCode, e.name_ar AS EmployeeName,
                e.branch_id AS BranchId, b.name_ar AS BranchName,
                d.work_date AS WorkDate, d.check_in AS CheckIn, d.check_out AS CheckOut,
                d.worked_hours AS WorkedHours, d.overtime_hours AS OvertimeHours,
                d.absence_hours AS AbsenceHours,
                d.weekend_overtime_hours AS WeekendOvertimeHours,
                d.weekend_overtime_multiplier AS WeekendOvertimeMultiplier,
                COALESCE(shift_hours.hours_per_day, 8) AS HoursPerDay,
                d.status AS Status
            FROM attendance_daily d
            JOIN employees e ON e.id = d.employee_id
            LEFT JOIN branches b ON b.id = e.branch_id
            LEFT JOIN LATERAL (
                SELECT ROUND((
                    EXTRACT(EPOCH FROM (
                        s.end_time - s.start_time
                        + CASE WHEN s.end_time <= s.start_time THEN interval '24 hours'
                               ELSE interval '0' END)) / 60)
                    - s.break_minutes, 0) / 60.0 AS hours_per_day
                FROM attendance_shift_assignments a
                JOIN attendance_shifts s ON s.id = a.shift_id
                WHERE a.employee_id = d.employee_id AND a.is_active AND s.is_active
                  AND a.effective_from <= d.work_date
                  AND (a.effective_to IS NULL OR a.effective_to >= d.work_date)
                ORDER BY a.effective_from DESC
                LIMIT 1
            ) shift_hours ON true
            WHERE d.work_date BETWEEN @from AND @to
              AND (@branchId IS NULL OR e.branch_id = @branchId)
              AND (@employeeId IS NULL OR d.employee_id = @employeeId)
            ORDER BY d.work_date DESC, e.code
            """, new { from, to, branchId, employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>دورات المرتبات الأخيرة (فترة المرتب وفترة المتغيرات) لاختيار الفترة في شاشة الحضور.</summary>
    public async Task<IReadOnlyList<PayrollRunWindow>> ListRunWindowsAsync(int limit = 24,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollRunWindow>(new CommandDefinition("""
            SELECT r.id AS Id, r.status AS Status, r.branch_id AS BranchId,
                b.name_ar AS BranchName, g.name_ar AS GroupName,
                r.salary_from AS SalaryFrom, r.salary_to AS SalaryTo,
                r.variables_from AS VariablesFrom, r.variables_to AS VariablesTo
            FROM payroll_runs r
            LEFT JOIN branches b ON b.id = r.branch_id
            LEFT JOIN payroll_groups g ON g.id = r.group_id
            ORDER BY r.salary_from DESC, r.variables_to DESC
            LIMIT @limit
            """, new { limit }, cancellationToken: ct));
        return rows.ToList();
    }
}
