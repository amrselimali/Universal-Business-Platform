using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollShiftRepository — الحضور المعياري للفروع وسياق وصول الموظف (0286).</summary>
public sealed partial class PayrollShiftRepository
{
    public async Task<IReadOnlyList<BranchAttendanceStandard>> ListBranchStandardsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<BranchAttendanceStandard>(new CommandDefinition("""
            SELECT b.id AS BranchId, b.name_ar AS BranchName,
                   to_char(s.standard_arrival_time, 'HH24:MI') AS StandardArrivalTime,
                   COALESCE(s.is_active, true) AS IsActive
            FROM branches b
            LEFT JOIN branch_attendance_standards s ON s.branch_id = b.id
            WHERE b.is_active
            ORDER BY b.name_ar
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task UpsertBranchStandardAsync(Guid branchId, string? standardArrivalTime,
        Guid? userId, CancellationToken ct = default)
    {
        TimeOnly? time = null;
        if (!string.IsNullOrWhiteSpace(standardArrivalTime))
        {
            if (!TimeOnly.TryParse(standardArrivalTime.Trim(), out var parsed))
                throw new ArgumentException("وقت الحضور المعياري يجب أن يكون بصيغة HH:mm.",
                    nameof(standardArrivalTime));
            time = parsed;
        }
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO branch_attendance_standards
                (branch_id, standard_arrival_time, is_active, updated_by)
            VALUES (@branchId, @time, true, @userId)
            ON CONFLICT (branch_id) DO UPDATE SET
                standard_arrival_time = EXCLUDED.standard_arrival_time,
                is_active = true, updated_by = EXCLUDED.updated_by, updated_at = now()
            """, new { branchId, time, userId }, cancellationToken: ct));
    }

    public async Task<(Guid? BranchId, int? LatenessGraceMinutes)> GetEmployeeArrivalContextAsync(
        Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<(Guid? BranchId, int? Grace)>(
            new CommandDefinition("""
                SELECT e.branch_id AS BranchId, p.lateness_grace_minutes AS Grace
                FROM employees e
                LEFT JOIN payroll_employee_profiles p ON p.employee_id = e.id
                WHERE e.id = @employeeId
                """, new { employeeId }, cancellationToken: ct));
        return (row.BranchId, row.Grace);
    }
}
