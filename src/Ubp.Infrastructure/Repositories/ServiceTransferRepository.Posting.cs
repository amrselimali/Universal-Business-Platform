using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>ترحيل تحويل الخدمات وقيد نقل دفعات العملاء المقدمة — 0315.</summary>
public sealed partial class ServiceTransferRepository
{
    public async Task<ServiceTransfer> PostAsync(Guid transferId, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PostCoreAsync(connection, tx, transferId, userId, ct);
        await tx.CommitAsync(ct);
        return (await GetAsync(transferId, ct))!;
    }

    /// <summary>
    /// ترحيل التحويل داخل معاملة قائمة (يُستخدم أيضًا عند اعتماد مراجعة الشفت).
    /// </summary>
    public static async Task PostCoreAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid transferId, Guid userId, CancellationToken ct = default)
    {
        var head = await connection.QuerySingleOrDefaultAsync<(Guid Id, Guid BranchId,
            string? DocNo, DateTime DocDate, Guid FromCustomerId, Guid ToCustomerId, string Status,
            Guid? TargetBookingId)>(new CommandDefinition("""
            SELECT id AS Id, branch_id AS BranchId, doc_no AS DocNo, doc_date AS DocDate,
                   from_customer_id AS FromCustomerId, to_customer_id AS ToCustomerId,
                   status AS Status, target_booking_id AS TargetBookingId
            FROM service_transfers WHERE id = @transferId FOR UPDATE
            """, new { transferId }, tx, cancellationToken: ct));

        if (head.Id == Guid.Empty) throw new NotFoundAppException();
        if (head.Status != ServiceTransferStatuses.Draft)
            throw new ValidationAppException("validation.transfer_not_draft");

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

        // الكمية والرصيد يُنقلان عند المسودة؛ مسودة قديمة بلا حجز مستهدف تُطبق هنا
        // بعد التحقق من الرصيد المدفوع داخل ApplyQuantitiesCoreAsync.
        var bookingId = head.TargetBookingId
            ?? await ApplyQuantitiesCoreAsync(connection, tx, transferId, userId, ct);

        var allocation = await connection.QuerySingleAsync<(int Lines, int Allocated,
            decimal Paid)>(new CommandDefinition("""
            SELECT count(*)::int AS Lines,
                   count(a.id)::int AS Allocated,
                   COALESCE(SUM(a.paid_amount), 0) AS Paid
            FROM service_transfer_lines l
            LEFT JOIN service_transfer_paid_allocations a
                   ON a.transfer_line_id = l.id AND a.status = 'active'
            WHERE l.transfer_id = @transferId
            """, new { transferId }, tx, cancellationToken: ct));
        var total = Math.Round(lines.Sum(l => l.Amount), 2, MidpointRounding.AwayFromZero);
        if (total > 0 && allocation.Allocated != allocation.Lines)
            throw new ValidationAppException("validation.transfer_repair_required");
        total = Math.Round(allocation.Paid, 2, MidpointRounding.AwayFromZero);

        // القيد: مدين دفعات مقدمة المحوَّل منه، دائن دفعات مقدمة المحوَّل إليه.
        Guid? entryId = null;
        if (total > 0)
            entryId = await PostTransferEntryAsync(connection, tx, head.BranchId, head.DocDate,
                head.DocNo ?? transferId.ToString("N")[..8], head.FromCustomerId,
                head.ToCustomerId, total, transferId, userId, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE service_transfers
            SET status = 'posted', posted_at = now(), posted_by = @userId,
                journal_entry_id = @entryId, target_booking_id = @bookingId
            WHERE id = @transferId
            """, new { userId, entryId, bookingId, transferId }, tx, cancellationToken: ct));
    }
}
