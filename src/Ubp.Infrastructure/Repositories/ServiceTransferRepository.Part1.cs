using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>قيد نقل دفعات العملاء المقدمة وقراءة تحويل الخدمات — 0315.</summary>
public sealed partial class ServiceTransferRepository
{
    internal static async Task<Guid> PostTransferEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, DateTime docDate, string docNo, Guid fromCustomerId,
        Guid toCustomerId, decimal amount, Guid transferId, Guid userId, CancellationToken ct,
        Guid? deferShiftId = null, string? descriptionOverride = null,
        string sourceType = "service_transfer")
    {
        var advances = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM posting_defaults WHERE setting_key = @key",
            new { key = PostingKeys.CustomerAdvances }, tx, cancellationToken: ct));
        if (advances is null || advances == Guid.Empty)
            throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                {
                    ["key"] = PostingKeys.CustomerAdvances, ["module"] = "pos"
                });

        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'sales' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var entryId = Guid.CreateVersion7();
        var description = descriptionOverride ?? $"نقل رصيد مدفوع بين عملاء {docNo}";
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    @sourceType, @transferId, @amount, @amount, @userId)
            """, new
        {
            entryId, journalId, branchId, date = docDate.Date, docNo, description, transferId,
            amount, userId, sourceType
        }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, customer_id,
                 branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @accountId, @description, @amount, 0, @fromCustomerId,
                    @branchId, @date),
                   (@id2, @entryId, 2, @accountId, @description, 0, @amount, @toCustomerId,
                    @branchId, @date)
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
            accountId = advances.Value, description, amount, toCustomerId, fromCustomerId,
            branchId, date = docDate.Date
        }, tx, cancellationToken: ct));

        // قيد إصلاح مسودة قديمة يرتبط بنفس شفت القيد الخاطئ؛ وإلا الشفت المفتوح.
        if (deferShiftId is { } shiftId)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE journal_entries SET shift_id = @shiftId WHERE id = @entryId",
                new { shiftId, entryId }, tx, cancellationToken: ct));
            return entryId;
        }
        if (await ShiftPostingGate.TryDeferAsync(connection, tx, branchId, entryId, ct))
            return entryId;

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        return entryId;
    }

    public async Task<ServiceTransfer?> GetAsync(Guid transferId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var head = await connection.QuerySingleOrDefaultAsync<ServiceTransfer>(new CommandDefinition("""
            SELECT st.id AS Id, st.branch_id AS BranchId, st.doc_no AS DocNo, st.doc_date AS DocDate,
                   st.from_customer_id AS FromCustomerId, fc.name_ar AS FromCustomerName,
                   st.to_customer_id AS ToCustomerId, tc.name_ar AS ToCustomerName,
                   st.status AS Status, st.total_quantity AS TotalQuantity,
                   st.total_amount AS TotalAmount, st.journal_entry_id AS JournalEntryId,
                   st.target_booking_id AS TargetBookingId, st.notes AS Notes,
                   st.created_at AS CreatedAt, st.posted_at AS PostedAt
            FROM service_transfers st
            JOIN customers fc ON fc.id = st.from_customer_id
            JOIN customers tc ON tc.id = st.to_customer_id
            WHERE st.id = @transferId
            """, new { transferId }, cancellationToken: ct));
        if (head is null) return null;

        head.Lines = (await connection.QueryAsync<ServiceTransferLine>(new CommandDefinition("""
            SELECT l.id AS Id, l.line_no AS LineNo, l.from_booking_line_id AS FromBookingLineId,
                   l.item_id AS ItemId, i.code AS ItemCode, i.name_ar AS ItemName,
                   l.unit_id AS UnitId, l.warehouse_id AS WarehouseId, l.quantity AS Quantity,
                   l.unit_price AS UnitPrice, l.amount AS Amount,
                   l.target_booking_line_id AS TargetBookingLineId,
                   l.paid_amount AS PaidAmount, l.cash_paid_amount AS CashPaidAmount
            FROM service_transfer_lines l
            JOIN items i ON i.id = l.item_id
            WHERE l.transfer_id = @transferId ORDER BY l.line_no
            """, new { transferId }, cancellationToken: ct))).ToList();
        return head;
    }

    public async Task<IReadOnlyList<ServiceTransfer>> ListAsync(Guid branchId, int limit = 100,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<ServiceTransfer>(new CommandDefinition("""
            SELECT st.id AS Id, st.branch_id AS BranchId, st.doc_no AS DocNo, st.doc_date AS DocDate,
                   st.from_customer_id AS FromCustomerId, fc.name_ar AS FromCustomerName,
                   st.to_customer_id AS ToCustomerId, tc.name_ar AS ToCustomerName,
                   st.status AS Status, st.total_quantity AS TotalQuantity,
                   st.total_amount AS TotalAmount, st.journal_entry_id AS JournalEntryId,
                   st.notes AS Notes, st.created_at AS CreatedAt, st.posted_at AS PostedAt
            FROM service_transfers st
            JOIN customers fc ON fc.id = st.from_customer_id
            JOIN customers tc ON tc.id = st.to_customer_id
            WHERE st.branch_id = @branchId
            ORDER BY st.created_at DESC
            LIMIT @limit
            """, new { branchId, limit }, cancellationToken: ct))).ToList();
    }
}
