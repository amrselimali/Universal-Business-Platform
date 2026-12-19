using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من ShiftEditRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class ShiftEditRepository
{
    /// <summary>
    /// حذف بند الحجز المنعكس لحجز التحويل مع مراعاة قيد عدم التنفيذ، وحذف حجز التحويل إن خلا.
    /// </summary>
    private static async Task DeleteTransferredBookingLineAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid targetBookingId, BookingLineDeleteRow target,
        CancellationToken ct)
    {
        await EnsureBookingLineHasNoUsageAsync(connection, tx, target.LineId, target.Delivered,
            target.Invoiced, target.Transferred, target.Settled, ct);
        var remainingTarget = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT count(*)::int FROM booking_lines WHERE booking_id = @doc AND id <> @line",
            new { doc = targetBookingId, line = target.LineId }, tx, cancellationToken: ct));
        if (remainingTarget == 0)
            await EnsureBookingIsEmptyDeletableAsync(connection, tx, targetBookingId, ct);

        await DeleteBookingLineCoreAsync(connection, tx, target.LineId, target.ItemId,
            target.WarehouseId, target.Reserved, ct);
        if (remainingTarget == 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM bookings WHERE id = @id", new { id = targetBookingId }, tx,
                cancellationToken: ct));
            return;
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings SET total_amount = COALESCE(
                (SELECT SUM(total_amount) FROM booking_lines WHERE booking_id = @id), 0)
            WHERE id = @id
            """, new { id = targetBookingId }, tx, cancellationToken: ct));
    }

    /// <summary>
    /// حذف سطر تحويل خدمات (مسودة): تُرتد الكمية إلى بند المصدر ويُحذف بند الحجز المنعكس
    /// لدى العميل المحوَّل إليه — بنفس قيد «لا تنفيذ على السطر».
    /// </summary>
    private static async Task<ShiftLineDeleteResult> DeleteTransferLineAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineDeleteInput input,
        CancellationToken ct)
    {
        if (input.LineId is not { } lineId)
            throw new ValidationAppException("validation.required_fields");
        var line = await connection.QuerySingleOrDefaultAsync<TransferLineDeleteRow>(
            new CommandDefinition("""
            SELECT l.transfer_id AS TransferId, l.line_no AS LineNo,
                   l.from_booking_line_id AS FromBookingLineId,
                   l.target_booking_line_id AS TargetBookingLineId, l.quantity AS Quantity,
                   t.status AS Status, t.target_booking_id AS TargetBookingId
            FROM service_transfer_lines l
            JOIN service_transfers t ON t.id = l.transfer_id
            WHERE l.id = @id AND l.transfer_id = @doc
            FOR UPDATE OF l, t
            """, new { id = lineId, doc = input.DocId }, tx, cancellationToken: ct));
        if (line is null) throw new NotFoundAppException();
        if (line.Status != ServiceTransferStatuses.Draft)
            throw new ValidationAppException("validation.shift_delete_not_draft");

        // 1) لا حذف إن استُخدم حجز المستلمة (تنفيذ/تحصيل/تحميل/تسوية/تحويل لغيرها).
        if (line.TargetBookingId is { } usedTarget)
            await ServiceTransferRepository.EnsureTargetUnusedAsync(connection, tx,
                usedTarget, ct);
        // التخصيص يُحذف أولاً لارتباطه بسطر المستلمة؛ حذفه يرد الرصيد للأصلية.
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM service_transfer_paid_allocations WHERE transfer_line_id = @id",
            new { id = lineId }, tx, cancellationToken: ct));

        // 2) بند الحجز المنعكس لدى العميل المحوَّل إليه (أُنشئ مع المسودة) يُحذف بنفس القيود.
        if (line.TargetBookingId is { } targetBooking)
        {
            var target = await connection.QuerySingleOrDefaultAsync<BookingLineDeleteRow>(
                new CommandDefinition("""
                SELECT l.id AS LineId, l.booking_id AS BookingId, b.status AS Status,
                       l.reserved_qty AS Reserved, l.delivered_qty AS Delivered,
                       l.invoiced_qty AS Invoiced, l.transferred_qty AS Transferred,
                       l.settled_qty AS Settled, l.item_id AS ItemId,
                       l.warehouse_id AS WarehouseId
                FROM booking_lines l JOIN bookings b ON b.id = l.booking_id
                WHERE l.booking_id = @booking
                  AND (@targetLineId::uuid IS NULL AND l.line_no = @lineNo
                       OR l.id = @targetLineId::uuid)
                FOR UPDATE OF l
                """, new { booking = targetBooking, lineNo = line.LineNo,
                    targetLineId = line.TargetBookingLineId }, tx,
                cancellationToken: ct));
            if (target is not null)
                await DeleteTransferredBookingLineAsync(connection, tx, targetBooking, target, ct);
        }

        // 3) إرجاع الكمية إلى بند المصدر (عكس ما تم عند إنشاء المسودة).
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_lines
            SET reserved_qty = reserved_qty + @qty,
                transferred_qty = transferred_qty - @qty
            WHERE id = @id
            """, new { qty = line.Quantity, id = line.FromBookingLineId }, tx, cancellationToken: ct));

        // 4) حذف سطر التحويل وإعادة حساب إجمالياته (أو حذف التحويل لخلوّه).
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM service_transfer_lines WHERE id = @id AND transfer_id = @doc",
            new { id = lineId, doc = input.DocId }, tx, cancellationToken: ct));
        var remaining = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT count(*)::int FROM service_transfer_lines WHERE transfer_id = @id",
            new { id = input.DocId }, tx, cancellationToken: ct));
        if (remaining == 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM service_transfers WHERE id = @id", new { id = input.DocId }, tx,
                cancellationToken: ct));
            return new ShiftLineDeleteResult { Deleted = true, DocumentDeleted = true };
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE service_transfers
            SET total_quantity = COALESCE(
                    (SELECT SUM(quantity) FROM service_transfer_lines WHERE transfer_id = @id), 0),
                total_amount = COALESCE(
                    (SELECT SUM(amount) FROM service_transfer_lines WHERE transfer_id = @id), 0)
            WHERE id = @id
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        return new ShiftLineDeleteResult { Deleted = true };
    }

    private sealed class TransferLineDeleteRow
    {
        public Guid TransferId { get; set; }
        public int LineNo { get; set; }
        public Guid FromBookingLineId { get; set; }
        public Guid? TargetBookingLineId { get; set; }
        public decimal Quantity { get; set; }
        public string Status { get; set; } = "";
        public Guid? TargetBookingId { get; set; }
    }
}
