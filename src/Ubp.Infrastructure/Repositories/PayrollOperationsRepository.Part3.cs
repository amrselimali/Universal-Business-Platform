using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollOperationsRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class PayrollOperationsRepository
{
    private static async Task<IReadOnlyList<OutstandingAdvanceRow>> QueryOutstandingAdvancesAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction? tx, Guid employeeId,
        CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<OutstandingAdvanceRow>(new CommandDefinition("""
            SELECT a.id AS AdvanceId, a.branch_id AS BranchId,
                   a.charge_account_id AS ChargeAccountId,
                   a.amount - COALESCE((SELECT SUM(s.amount)
                                        FROM employee_advance_settlements s
                                        WHERE s.advance_id = a.id), 0) AS RemainingAmount
            FROM employee_advances a
            WHERE a.employee_id = @employeeId AND a.status = 'posted'
            """, new { employeeId }, tx, cancellationToken: ct))).ToList();
        return rows.Where(x => x.RemainingAmount > 0).ToList();
    }

    private static async Task<IReadOnlyList<OutstandingPenaltyRow>> QueryOutstandingPenaltiesAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction? tx, Guid employeeId,
        CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<OutstandingPenaltyRow>(new CommandDefinition("""
            SELECT p.id AS PenaltyId, p.source_line_id AS SourceLineId,
                   p.branch_id AS BranchId, p.debit_account_id AS DebitAccountId,
                   p.amount - COALESCE((SELECT SUM(s.amount)
                                        FROM employee_advance_settlements s
                                        WHERE s.source_line_id = p.source_line_id), 0)
                       AS RemainingAmount
            FROM employee_penalties p
            WHERE p.employee_id = @employeeId
            """, new { employeeId }, tx, cancellationToken: ct))).ToList();
        return rows.Where(x => x.RemainingAmount > 0).ToList();
    }

    private sealed class DueAdvanceConsumedRaw
    {
        public Guid InstallmentId { get; set; }
        public Guid AdvanceId { get; set; }
        public Guid BranchId { get; set; }
        public Guid ChargeAccountId { get; set; }
        public decimal DueAmount { get; set; }
        public DateTime DueDate { get; set; }
    }

    private sealed class DueAdvanceInstallmentRaw
    {
        public Guid InstallmentId { get; set; }
        public Guid AdvanceId { get; set; }
        public Guid BranchId { get; set; }
        public Guid ChargeAccountId { get; set; }
        public DateTime DueDate { get; set; }
        public int No { get; set; }
        public decimal InstallmentAmount { get; set; }
        public decimal InstallmentPaid { get; set; }
        public decimal AdvanceRemaining { get; set; }
    }

    private sealed class DuePenaltyInstallmentRaw
    {
        public Guid InstallmentId { get; set; }
        public Guid PenaltyId { get; set; }
        public Guid? SourceLineId { get; set; }
        public Guid BranchId { get; set; }
        public Guid DebitAccountId { get; set; }
        public DateTime DueDate { get; set; }
        public int No { get; set; }
        public decimal InstallmentAmount { get; set; }
        public decimal InstallmentPaid { get; set; }
        public decimal PenaltyRemaining { get; set; }
        public string Kind { get; set; } = "manual";
    }

    private sealed class DuePenaltyRaw
    {
        public Guid PenaltyId { get; set; }
        public Guid? SourceLineId { get; set; }
        public Guid? InstallmentId { get; set; }
        public Guid BranchId { get; set; }
        public Guid DebitAccountId { get; set; }
        public decimal PenaltyRemaining { get; set; }
        public DateTime DueDate { get; set; }
        public string Kind { get; set; } = "manual";
    }

    public async Task<PayrollLeaveRequest?> GetLeaveAsync(Guid leaveId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollLeaveRequest>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, leave_type_code AS LeaveTypeCode,
                   from_date AS FromDate, to_date AS ToDate, days AS Days, status AS Status
            FROM leave_requests WHERE id = @leaveId
            """, new { leaveId }, cancellationToken: ct));
    }

    public async Task<bool> ApproveLeaveAsync(Guid leaveId, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE leave_requests SET status = 'approved'
            WHERE id = @leaveId AND status <> 'approved'
            """, new { leaveId }, cancellationToken: ct)) == 1;
    }

    public async Task<int> ApproveAttendanceAsync(DateOnly from, DateOnly to,
        IReadOnlyCollection<Guid>? employeeIds, Guid userId,
        Guid? branchId = null, CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        // فلتر الفرع يُحترم (0292): الاعتماد على المعروض فقط لا كل الفروع.
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE attendance_daily d
            SET status = 'approved', version = d.version + 1
            FROM employees e
            WHERE e.id = d.employee_id
              AND d.work_date BETWEEN @from AND @to
              AND d.status <> 'approved'
              AND (cardinality(@employeeIds) = 0 OR d.employee_id = ANY(@employeeIds))
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId)
              AND (@canViewSenior OR NOT e.is_senior_management)
            """, new { from, to, employeeIds = employeeIds?.ToArray() ?? Array.Empty<Guid>(),
                branchId, canViewSenior = CanViewSenior },
            cancellationToken: ct));
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw new ArgumentException("The date range is invalid.");
    }
}
