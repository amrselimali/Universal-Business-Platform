using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollShiftRepository — إسناد الورديات للموظفين (تقسيم سقف 300 سطر).</summary>
public sealed partial class PayrollShiftRepository
{
    public async Task<IReadOnlyList<AttendanceShiftAssignment>> ListAssignmentsAsync(Guid? employeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AttendanceShiftAssignment>(new CommandDefinition("""
            SELECT a.id AS Id, a.employee_id AS EmployeeId, a.shift_id AS ShiftId,
                   s.code AS ShiftCode, a.effective_from AS EffectiveFrom, a.effective_to AS EffectiveTo
            FROM attendance_shift_assignments a
            JOIN attendance_shifts s ON s.id = a.shift_id
            WHERE a.is_active AND (@employeeId IS NULL OR a.employee_id = @employeeId)
              AND (@canViewSenior OR NOT EXISTS (SELECT 1 FROM employees se
                    WHERE se.id = a.employee_id AND se.is_senior_management))
            ORDER BY a.effective_from DESC
            LIMIT 500
            """, new { employeeId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> AssignAsync(AttendanceShiftAssignment assignment, CancellationToken ct = default)
    {
        if (assignment.EffectiveTo is not null && assignment.EffectiveTo < assignment.EffectiveFrom)
            throw new ArgumentException("Shift assignment effective range is invalid.", nameof(assignment));

        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO attendance_shift_assignments
                (id, employee_id, shift_id, effective_from, effective_to, is_active)
            VALUES (@Id, @EmployeeId, @ShiftId, @EffectiveFrom, @EffectiveTo, true)
            ON CONFLICT (employee_id, effective_from) DO UPDATE SET
                shift_id = EXCLUDED.shift_id, effective_to = EXCLUDED.effective_to, is_active = true
            RETURNING id
            """, new
        {
            Id = assignment.Id == Guid.Empty ? Guid.NewGuid() : assignment.Id,
            assignment.EmployeeId, assignment.ShiftId, assignment.EffectiveFrom, assignment.EffectiveTo
        }, cancellationToken: ct));
    }

    public async Task<AttendanceShiftAssignment?> GetAssignmentAsync(Guid employeeId, DateOnly date,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<AttendanceShiftAssignment>(new CommandDefinition("""
            SELECT a.id AS Id, a.employee_id AS EmployeeId, a.shift_id AS ShiftId,
                   s.code AS ShiftCode, a.effective_from AS EffectiveFrom, a.effective_to AS EffectiveTo
            FROM attendance_shift_assignments a
            JOIN attendance_shifts s ON s.id = a.shift_id
            WHERE a.employee_id = @employeeId AND a.is_active
              AND a.effective_from <= @date AND (a.effective_to IS NULL OR a.effective_to >= @date)
            ORDER BY a.effective_from DESC
            LIMIT 1
            """, new { employeeId, date }, cancellationToken: ct));
    }

}
