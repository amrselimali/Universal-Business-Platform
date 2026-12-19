using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>عكس تحويل مرحّل غير مستخدم وفحص قيد التحويل القديم — 0315.</summary>
public sealed partial class ServiceTransferRepository
{
    public async Task<ServiceTransfer> ReverseAsync(Guid transferId, string? reason,
        Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var head = await connection.QuerySingleOrDefaultAsync<RepairHead>(
            new CommandDefinition("""
            SELECT st.id AS Id, st.branch_id AS BranchId, br.name_ar AS BranchName,
                   st.doc_no AS DocNo,
                   st.doc_date AS DocDate, st.from_customer_id AS FromCustomerId,
                   st.to_customer_id AS ToCustomerId, st.status AS Status,
                   st.total_amount AS TotalAmount, st.journal_entry_id AS JournalEntryId,
                   je.status AS JournalStatus, je.shift_id AS JournalShiftId,
                   st.target_booking_id AS TargetBookingId
            FROM service_transfers st
            JOIN branches br ON br.id = st.branch_id
            LEFT JOIN journal_entries je ON je.id = st.journal_entry_id
            WHERE st.id = @transferId FOR UPDATE OF st
            """, new { transferId }, tx, cancellationToken: ct));
        if (head is null) throw new NotFoundAppException();
        if (head.Status != ServiceTransferStatuses.Posted ||
            head.TargetBookingId is not { } targetBookingId)
            throw new ValidationAppException("validation.transfer_edit_locked");
        await EnsureTargetUnusedAsync(connection, tx, targetBookingId, ct);

        var lines = (await connection.QueryAsync<(Guid Id, Guid FromBookingLineId,
            Guid TargetBookingLineId, decimal Quantity, decimal Paid)>(
            new CommandDefinition("""
            SELECT l.id AS Id, l.from_booking_line_id AS FromBookingLineId,
                   a.target_booking_line_id AS TargetBookingLineId,
                   l.quantity AS Quantity, a.paid_amount AS Paid
            FROM service_transfer_lines l
            JOIN service_transfer_paid_allocations a
                 ON a.transfer_line_id = l.id AND a.status = 'active'
            WHERE l.transfer_id = @transferId
            """, new { transferId }, tx, cancellationToken: ct))).ToList();
        var lineCount = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT count(*)::int FROM service_transfer_lines WHERE transfer_id = @transferId",
            new { transferId }, tx, cancellationToken: ct));
        if (lines.Count != lineCount)
            throw new ValidationAppException("validation.transfer_repair_required");

        Guid? reversalEntryId = null;
        var paidTotal = lines.Sum(l => l.Paid);
        if (paidTotal > 0)
        {
            if (head.JournalEntryId is not { } oldEntryId)
                throw new ValidationAppException("validation.transfer_repair_required");
            if (head.JournalStatus == "draft")
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE journal_entries SET status = 'cancelled'
                    WHERE id = @oldEntryId AND status = 'draft'
                    """, new { oldEntryId }, tx, cancellationToken: ct));
            else if (head.JournalStatus == "posted")
                reversalEntryId = await PostTransferEntryAsync(connection, tx, head.BranchId,
                    DateTime.Today, head.DocNo ?? transferId.ToString("N")[..8],
                    head.ToCustomerId, head.FromCustomerId, paidTotal, transferId, userId, ct,
                    descriptionOverride: $"عكس نقل رصيد مدفوع {head.DocNo}",
                    sourceType: "service_transfer_reversal");
            else
                throw new ValidationAppException("validation.transfer_repair_required");
        }

        foreach (var line in lines)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE booking_lines
                SET reserved_qty = reserved_qty + @Quantity,
                    transferred_qty = transferred_qty - @Quantity
                WHERE id = @FromBookingLineId;
                UPDATE booking_lines
                SET cancelled_qty = quantity, reserved_qty = 0, transferred_qty = 0
                WHERE id = @TargetBookingLineId
                """, new { line.Quantity, line.FromBookingLineId, line.TargetBookingLineId },
                tx, cancellationToken: ct));
        }
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings SET status = 'cancelled' WHERE id = @targetBookingId;
            UPDATE service_transfer_paid_allocations a
            SET status = 'reversed', reversed_at = now(), reversed_by = @userId,
                reversal_journal_entry_id = @reversalEntryId
            FROM service_transfer_lines l
            WHERE a.transfer_line_id = l.id AND l.transfer_id = @transferId
              AND a.status = 'active';
            UPDATE service_transfers
            SET status = 'reversed', reversed_at = now(), reversed_by = @userId,
                reverse_reason = @reason, reversal_journal_entry_id = @reversalEntryId
            WHERE id = @transferId
            """, new { targetBookingId, userId, reversalEntryId, transferId, reason },
            tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return (await GetAsync(transferId, ct))!;
    }
    private static async Task<string?> JournalBlockAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, RepairCandidate candidate, CancellationToken ct)
    {
        var head = candidate.Head;
        if (head.Status == ServiceTransferStatuses.Draft)
            return head.JournalEntryId is null ? null : "journal_missing";
        if (candidate.Value == 0)
            return head.JournalEntryId is null ? null : "journal_missing";
        if (head.JournalEntryId is not { } entryId ||
            head.JournalStatus is not ("draft" or "posted"))
            return "journal_missing";
        var receivable = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM posting_defaults WHERE setting_key = @key",
            new { key = PostingKeys.CustomerReceivable }, tx, cancellationToken: ct));
        var matches = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT count(*) = 2
               AND bool_and(account_id = @receivable)
               AND bool_and((customer_id = @toCustomer AND debit = @amount AND credit = 0)
                         OR (customer_id = @fromCustomer AND credit = @amount AND debit = 0))
            FROM journal_entry_lines WHERE entry_id = @entryId
            """, new
        {
            entryId, receivable, toCustomer = head.ToCustomerId,
            fromCustomer = head.FromCustomerId, amount = head.TotalAmount
        }, tx, cancellationToken: ct));
        return matches ? null : "journal_missing";
    }
}
