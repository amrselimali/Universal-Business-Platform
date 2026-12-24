using Dapper;

namespace Ubp.Infrastructure.Repositories;

/// <summary>تصحيحات الحضور: قفل دورة معتمدة، حذف يوم، تراجع اعتماد (0292).</summary>
public sealed partial class PayrollOperationsRepository
{
    /// <summary>
    /// هل يدخل يوم الموظف في دورة مرتبات معتمدة/مرحّلة/مدفوعة/مغلقة له نتيجة
    /// فيها وفترة متغيراتها تغطي اليوم؟ عندها يُمنع الحذف والتعديل والتراجع.
    /// </summary>
    public async Task<bool> IsAttendanceLockedByPayrollAsync(Guid employeeId, DateOnly workDate,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1
                FROM payroll_runs r
                JOIN payroll_results res ON res.payroll_run_id = r.id
                WHERE res.employee_id = @employeeId
                  AND r.status IN ('approved', 'posted', 'partially_paid', 'paid', 'closed')
                  AND @workDate BETWEEN r.variables_from AND r.variables_to)
            """, new { employeeId, workDate }, cancellationToken: ct));
    }

    /// <summary>يحذف صف يومية حضور واحداً (بعد إلغاء بصماته في الخدمة).</summary>
    public async Task<bool> DeleteAttendanceDayAsync(Guid employeeId, DateOnly workDate,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM attendance_daily
            WHERE employee_id = @employeeId AND work_date = @workDate
            """, new { employeeId, workDate }, cancellationToken: ct)) == 1;
    }

    /// <summary>
    /// تراجع اعتماد يوميات في نطاق: approved تعود processed إن اكتمل وقتاها
    /// وإلا raw، فتُحرَّر وتُحذف من جديد. يعيد عدد الصفوف.
    /// </summary>
    public async Task<int> UnapproveAttendanceAsync(DateOnly from, DateOnly to,
        IReadOnlyCollection<Guid>? employeeIds,
        Guid? branchId = null, CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE attendance_daily d
            SET status = CASE WHEN d.check_in IS NOT NULL AND d.check_out IS NOT NULL
                              THEN 'processed' ELSE 'raw' END,
                version = d.version + 1
            FROM employees e
            WHERE e.id = d.employee_id
              AND d.work_date BETWEEN @from AND @to
              AND d.status = 'approved'
              AND (cardinality(@employeeIds) = 0 OR d.employee_id = ANY(@employeeIds))
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId)
              AND (@canViewSenior OR NOT e.is_senior_management)
            """, new { from, to, employeeIds = employeeIds?.ToArray() ?? Array.Empty<Guid>(),
                branchId, canViewSenior = CanViewSenior },
            cancellationToken: ct));
    }
}
