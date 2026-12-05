using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من ServiceTransferRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class ServiceTransferRepository
{
    /// <summary>
    /// نقل الكميات فعليًا (خصم من المحوَّل منه وإنشاء حجز للمحوَّل إليه) — يُنفَّذ عند إنشاء
    /// المسودة حتى تظهر في الخدمات المحجوزة وتكون قابلةً للتنفيذ قبل الترحيل. idempotent عبر
    /// target_booking_id (لا يُنفَّذ مرتين).
    /// </summary>
    public static async Task<Guid> ApplyQuantitiesCoreAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid transferId, Guid userId, CancellationToken ct = default)
    {
        var head = await connection.QuerySingleOrDefaultAsync<(Guid Id, Guid BranchId,
            string? DocNo, DateTime DocDate, Guid ToCustomerId, string Status,
            Guid? TargetBookingId)>(new CommandDefinition("""
            SELECT id AS Id, branch_id AS BranchId, doc_no AS DocNo, doc_date AS DocDate,
                   to_customer_id AS ToCustomerId, status AS Status,
                   target_booking_id AS TargetBookingId
            FROM service_transfers WHERE id = @transferId FOR UPDATE
            """, new { transferId }, tx, cancellationToken: ct));
        if (head.Id == Guid.Empty) throw new NotFoundAppException();
        if (head.Status != ServiceTransferStatuses.Draft)
            throw new ValidationAppException("validation.transfer_not_draft");
        if (head.TargetBookingId is { } existing) return existing;

        var lines = (await connection.QueryAsync<(Guid Id, int LineNo, Guid FromBookingLineId,
            Guid ItemId, Guid UnitId, Guid WarehouseId, decimal Quantity, decimal UnitPrice,
            decimal Amount)>(new CommandDefinition("""
            SELECT id AS Id, line_no AS LineNo, from_booking_line_id AS FromBookingLineId,
                   item_id AS ItemId, unit_id AS UnitId, warehouse_id AS WarehouseId,
                   quantity AS Quantity, unit_price AS UnitPrice, amount AS Amount
            FROM service_transfer_lines WHERE transfer_id = @transferId ORDER BY line_no
            """, new { transferId }, tx, cancellationToken: ct))).ToList();
        if (lines.Count == 0)
            throw new ValidationAppException("validation.document_has_no_lines");
        var total = Math.Round(lines.Sum(l => l.Amount), 2, MidpointRounding.AwayFromZero);

        foreach (var line in lines)
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE booking_lines
                SET reserved_qty = reserved_qty - @quantity,
                    transferred_qty = transferred_qty + @quantity
                WHERE id = @id AND reserved_qty >= @quantity
                """, new { quantity = line.Quantity, id = line.FromBookingLineId }, tx,
                cancellationToken: ct));
            if (affected == 0)
                throw new ValidationAppException("validation.transfer_quantity_exceeds");
        }

        var bookingId = Guid.CreateVersion7();
        var bookNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('BOOK'::varchar, @branchId::uuid, @date::date,
                                        'BK'::varchar, 6::smallint)
            """, new { branchId = head.BranchId, date = head.DocDate.Date }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO bookings
                (id, branch_id, doc_no, booking_date, status, customer_id, source,
                 total_amount, notes, created_by)
            VALUES (@bookingId, @branchId, @bookNo, @date, 'confirmed', @toCustomerId, 'transfer',
                    @total, @notes, @userId)
            """, new
        {
            bookingId, branchId = head.BranchId, bookNo, date = head.DocDate.Date,
            toCustomerId = head.ToCustomerId, total, notes = $"تحويل خدمات {head.DocNo}", userId
        }, tx, cancellationToken: ct));
        foreach (var line in lines)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO booking_lines
                    (id, booking_id, line_no, item_id, unit_id, warehouse_id, quantity,
                     unit_price, net_amount, tax_amount, total_amount, reserved_qty,
                     transferred_qty)
                VALUES (@id, @bookingId, @lineNo, @itemId, @unitId, @warehouseId, @quantity,
                        @unitPrice, @amount, 0, @amount, @quantity, -@quantity)
                """, new
            {
                id = Guid.CreateVersion7(), bookingId, lineNo = line.LineNo,
                itemId = line.ItemId, unitId = line.UnitId, warehouseId = line.WarehouseId,
                quantity = line.Quantity, unitPrice = line.UnitPrice, amount = line.Amount
            }, tx, cancellationToken: ct));
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE service_transfers SET target_booking_id = @bookingId WHERE id = @transferId",
            new { bookingId, transferId }, tx, cancellationToken: ct));
        return bookingId;
    }

    private static async Task<Guid> PostTransferEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, DateTime docDate, string docNo, Guid fromCustomerId,
        Guid toCustomerId, decimal amount, Guid transferId, Guid userId, CancellationToken ct)
    {
        var receivable = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM posting_defaults WHERE setting_key = @key",
            new { key = PostingKeys.CustomerReceivable }, tx, cancellationToken: ct));
        if (receivable is null || receivable == Guid.Empty)
            throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                {
                    ["key"] = PostingKeys.CustomerReceivable, ["module"] = "pos"
                });

        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'sales' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var entryId = Guid.CreateVersion7();
        var description = $"تحويل خدمات بين عملاء {docNo}";
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    'service_transfer', @transferId, @amount, @amount, @userId)
            """, new
        {
            entryId, journalId, branchId, date = docDate.Date, docNo, description, transferId,
            amount, userId
        }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, customer_id,
                 branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @accountId, @description, @amount, 0, @toCustomerId,
                    @branchId, @date),
                   (@id2, @entryId, 2, @accountId, @description, 0, @amount, @fromCustomerId,
                    @branchId, @date)
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
            accountId = receivable.Value, description, amount, toCustomerId, fromCustomerId,
            branchId, date = docDate.Date
        }, tx, cancellationToken: ct));

        // أثناء شفت مفتوح: يبقى القيد مسودة مرتبطة بالشفت ويُعتمد عند اعتماد المراجعة — 0220.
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
                   l.unit_price AS UnitPrice, l.amount AS Amount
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
