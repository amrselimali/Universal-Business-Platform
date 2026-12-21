using Dapper;
using Npgsql;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollSettlementRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class PayrollSettlementRepository
{
    public async Task<bool> ApplyApprovalAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, Guid? accrualEntryId, IReadOnlyList<Guid> clearingEntryIds, Guid approvedBy,
        string? note, CancellationToken ct = default)
    {
        // الطفيفة 1 (0259): الأول في العمود الأحادي للتوافق، والكل في جدول الربط.
        var firstClearingEntryId = clearingEntryIds.Count > 0 ? (Guid?)clearingEntryIds[0] : null;
        var applied = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_final_settlements
            SET status = 'approved', approved_by = @approvedBy, approved_at = now(),
                approval_note = @note, journal_entry_id = @accrualEntryId,
                settlement_journal_id = @firstClearingEntryId
            WHERE id = @settlementId AND status = 'calculated'
            """, new { settlementId, approvedBy, note, accrualEntryId, firstClearingEntryId },
            tx, cancellationToken: ct)) == 1;
        if (!applied) return false;
        foreach (var entryId in clearingEntryIds.Distinct())
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_final_settlement_clearing_entries
                    (settlement_id, journal_entry_id)
                VALUES (@settlementId, @entryId)
                ON CONFLICT (settlement_id, journal_entry_id) DO NOTHING
                """, new { settlementId, entryId }, tx, cancellationToken: ct));
        return true;
    }

    public async Task RecordApprovalDetailsAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, Guid? claimAdvanceId, bool includesMonthNet, decimal netSalary,
        string? prevProfileStatus, bool? prevEmployeeActive, CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_final_settlements
            SET claim_advance_id = @claimAdvanceId, includes_month_net = @includesMonthNet,
                net_salary = @netSalary, prev_profile_status = @prevProfileStatus,
                prev_employee_active = @prevEmployeeActive
            WHERE id = @settlementId
            """, new { settlementId, claimAdvanceId, includesMonthNet, netSalary,
                prevProfileStatus, prevEmployeeActive }, tx, cancellationToken: ct));

    public async Task<IReadOnlyList<PayrollSettlementEntryState>> ListSettlementJournalEntriesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid settlementId,
        CancellationToken ct = default) =>
        (await connection.QueryAsync<PayrollSettlementEntryState>(new CommandDefinition("""
            SELECT id AS EntryId, status AS EntryStatus, is_reversed AS IsReversed
            FROM journal_entries
            WHERE source_type = 'employee_advance_settlement'
              AND reference = @reference
            ORDER BY created_at
            """, new { reference = $"PAYROLL-STL-CLR-{settlementId:N}" }, tx,
            cancellationToken: ct))).ToList();

    public async Task<PayrollSettlementEntryState?> GetJournalEntryStateAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid entryId,
        CancellationToken ct = default) =>
        await connection.QuerySingleOrDefaultAsync<PayrollSettlementEntryState>(new CommandDefinition("""
            SELECT id AS EntryId, status AS EntryStatus, is_reversed AS IsReversed
            FROM journal_entries WHERE id = @entryId
            """, new { entryId }, tx, cancellationToken: ct));

    public async Task<bool> CancelSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, Guid userId, string? note, CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_final_settlements
            SET status = 'cancelled', cancelled_at = now(), cancelled_by = @userId,
                cancel_note = @note
            WHERE id = @settlementId AND status IN ('calculated', 'approved')
              AND paid_at IS NULL
            """, new { settlementId, userId, note }, tx, cancellationToken: ct)) == 1;

    public async Task<IReadOnlyList<Guid>> DetachFinalSettlementClearingRowsAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, IReadOnlyList<Guid> clearingEntryIds,
        CancellationToken ct = default)
    {
        if (clearingEntryIds.Count == 0) return Array.Empty<Guid>();
        var lines = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT source_line_id FROM employee_advance_settlements
            WHERE journal_entry_id = ANY(@clearingEntryIds)
              AND origin = 'engine' AND source_line_id IS NOT NULL
            """, new { clearingEntryIds = clearingEntryIds.ToArray() }, tx,
            cancellationToken: ct))).ToList();
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advance_settlements
            SET advance_id = NULL, source_line_id = NULL
            WHERE journal_entry_id = ANY(@clearingEntryIds) AND origin = 'engine'
            """, new { clearingEntryIds = clearingEntryIds.ToArray() }, tx,
            cancellationToken: ct));
        return lines;
    }

    public async Task RestorePenaltyInstallmentsAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, IReadOnlyList<Guid> sourceLineIds, CancellationToken ct = default)
    {
        foreach (var lineId in sourceLineIds.Distinct())
        {
            var penaltyId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                SELECT id FROM employee_penalties WHERE source_line_id = @lineId
                """, new { lineId }, tx, cancellationToken: ct));
            if (penaltyId is null) continue;
            var settled = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
                SELECT COALESCE(SUM(amount), 0) FROM employee_advance_settlements
                WHERE source_line_id = @lineId
                """, new { lineId }, tx, cancellationToken: ct));
            var installments = (await connection.QueryAsync<(Guid Id, decimal Amount)>(
                new CommandDefinition("""
                    SELECT id AS Id, amount AS Amount FROM employee_penalty_installments
                    WHERE penalty_id = @penaltyId AND superseded_at IS NULL
                    ORDER BY no
                    """, new { penaltyId }, tx, cancellationToken: ct))).ToList();
            var remaining = settled;
            foreach (var (id, amount) in installments)
            {
                var paid = Math.Min(Math.Max(remaining, 0), amount);
                remaining -= paid;
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE employee_penalty_installments
                    SET paid_amount = @paid,
                        status = CASE WHEN @paid >= amount - 0.005 THEN 'paid'
                                      WHEN @paid > 0 THEN 'partial' ELSE 'open' END
                    WHERE id = @id
                    """, new { id, paid }, tx, cancellationToken: ct));
            }
        }
    }

    public async Task MarkPaidAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, DateTime paidAt, Guid paymentEntryId,
        CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_final_settlements
            SET paid_at = @paidAt, payment_journal_entry_id = @paymentEntryId
            WHERE id = @settlementId
            """, new { settlementId, paidAt, paymentEntryId }, tx, cancellationToken: ct));

    public async Task<(Guid? JournalEntryId, string Status)?> GetClaimAdvanceAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid advanceId,
        CancellationToken ct = default)
    {
        var row = await connection.QuerySingleOrDefaultAsync<(Guid? JournalEntryId, string Status)>(
            new CommandDefinition("""
                SELECT journal_entry_id AS JournalEntryId, status AS Status
                FROM employee_advances WHERE id = @advanceId
                """, new { advanceId }, tx, cancellationToken: ct));
        return row.Status is null ? null : row;
    }

    public async Task<decimal> GetClaimAdvanceCollectedAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid advanceId, CancellationToken ct = default) =>
        await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(amount), 0) FROM employee_advance_settlements
            WHERE advance_id = @advanceId
            """, new { advanceId }, tx, cancellationToken: ct));

    public async Task<bool> CancelClaimAdvanceAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid advanceId, CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advances SET status = 'cancelled'
            WHERE id = @advanceId AND status = 'posted'
            """, new { advanceId }, tx, cancellationToken: ct)) == 1;

    public async Task RestoreEmployeeProfileAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid employeeId, string status, CancellationToken ct = default)
    {
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_employee_profiles
            SET status = @status, service_end_date = NULL,
                version = version + 1, updated_at = now()
            WHERE employee_id = @employeeId
            """, new { employeeId, status }, tx, cancellationToken: ct));
        if (updated == 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_employee_profiles (employee_id, status)
                VALUES (@employeeId, @status)
                """, new { employeeId, status }, tx, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollSettlementSummary>> ListAsync(Guid? employeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollSettlementSummary>(new CommandDefinition("""
            SELECT s.id AS Id, s.employee_id AS EmployeeId,
                   COALESCE(e.name_ar, '') AS EmployeeName,
                   s.termination_date AS TerminationDate,
                   s.net_settlement AS NetSettlement, s.status AS Status,
                   s.settlement_type AS SettlementType, s.paid_at AS PaidAt,
                   s.cancelled_at AS CancelledAt, u.username AS CancelledByName,
                   s.cancel_note AS CancelNote
            FROM payroll_final_settlements s
            LEFT JOIN employees e ON e.id = s.employee_id
            LEFT JOIN users u ON u.id = s.cancelled_by
            WHERE (@employeeId IS NULL OR s.employee_id = @employeeId)
              AND (@canViewSenior OR e.id IS NULL OR NOT e.is_senior_management)
            ORDER BY s.created_at DESC
            LIMIT 50
            """, new { employeeId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }
}
