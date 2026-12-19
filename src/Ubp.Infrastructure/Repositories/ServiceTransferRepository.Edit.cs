using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>تعديل كمية سطر تحويل مسودة مع إعادة حساب تخصيص الرصيد المدفوع — 0315.</summary>
public sealed partial class ServiceTransferRepository
{
    internal static async Task UpdateDraftLineQuantityAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid transferLineId, decimal newQty,
        CancellationToken ct = default)
    {
        if (newQty <= 0)
            throw new ValidationAppException("validation.quantity_invalid");
        var line = await connection.QuerySingleOrDefaultAsync<(Guid TransferId, int LineNo,
            Guid FromBookingLineId, Guid? TargetBookingLineId, decimal Quantity,
            decimal Amount, string Status, Guid? TargetBookingId, Guid SourceBookingId,
            string? SourceBookingNo, decimal SourceQuantity, decimal SourceNet,
            decimal SourceTax, decimal SourceTotal)>(new CommandDefinition("""
            SELECT l.transfer_id AS TransferId, l.line_no AS LineNo,
                   l.from_booking_line_id AS FromBookingLineId,
                   l.target_booking_line_id AS TargetBookingLineId,
                   l.quantity AS Quantity, l.amount AS Amount, t.status AS Status,
                   t.target_booking_id AS TargetBookingId, b.id AS SourceBookingId,
                   b.doc_no AS SourceBookingNo, bl.quantity AS SourceQuantity,
                   bl.net_amount AS SourceNet, bl.tax_amount AS SourceTax,
                   bl.total_amount AS SourceTotal
            FROM service_transfer_lines l
            JOIN service_transfers t ON t.id = l.transfer_id
            JOIN booking_lines bl ON bl.id = l.from_booking_line_id
            JOIN bookings b ON b.id = bl.booking_id
            WHERE l.id = @id FOR UPDATE OF l, t
            """, new { id = transferLineId }, tx, cancellationToken: ct));
        if (line.TransferId == Guid.Empty) throw new NotFoundAppException();
        if (line.Status != ServiceTransferStatuses.Draft)
            throw new ValidationAppException("validation.shift_edit_locked");
        if (line.TargetBookingId is not { } targetBookingId)
            throw new ValidationAppException("validation.transfer_repair_required");
        await EnsureTargetUnusedAsync(connection, tx, targetBookingId, ct);

        var targetLineId = line.TargetBookingLineId ?? await connection.ExecuteScalarAsync<Guid?>(
            new CommandDefinition("""
                SELECT id FROM booking_lines WHERE booking_id = @b AND line_no = @lineNo
                """, new { b = targetBookingId, lineNo = line.LineNo }, tx,
                cancellationToken: ct));
        if (targetLineId is null)
            throw new ValidationAppException("validation.transfer_repair_required");

        var allocation = await connection.QuerySingleOrDefaultAsync<(Guid Id, decimal Paid,
            decimal Cash)>(new CommandDefinition("""
            SELECT id AS Id, paid_amount AS Paid, cash_paid_amount AS Cash
            FROM service_transfer_paid_allocations
            WHERE transfer_line_id = @id AND status = 'active' FOR UPDATE
            """, new { id = transferLineId }, tx, cancellationToken: ct));
        if (allocation.Id == Guid.Empty && line.Amount > 0)
            throw new ValidationAppException("validation.transfer_repair_required");

        var delta = newQty - line.Quantity;
        if (delta == 0) return;
        var value = ProportionalValue(newQty, line.SourceQuantity, line.SourceTotal,
            line.SourceNet, line.SourceTax);
        var valueDelta = value.Value - line.Amount;

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT id FROM bookings WHERE id = @id FOR UPDATE",
            new { id = line.SourceBookingId }, tx, cancellationToken: ct));
        var cash = line.Amount > 0 && value.Value < line.Amount
            ? Math.Round(allocation.Cash * value.Value / line.Amount, 2,
                MidpointRounding.AwayFromZero)
            : Math.Min(allocation.Cash, value.Value);
        if (valueDelta > 0)
        {
            var available = await AvailablePaidAsync(connection, tx, line.SourceBookingId, ct);
            if (valueDelta > available.Total + 0.005m)
                throw new ValidationAppException("validation.transfer_paid_balance_exceeds",
                    new Dictionary<string, string>
                    {
                        ["available"] = available.Total.ToString("N2"),
                        ["requested"] = valueDelta.ToString("N2"),
                        ["booking"] = line.SourceBookingNo ?? "—"
                    });
            cash = allocation.Cash + Math.Min(valueDelta, available.Cash);
        }

        if (delta > 0)
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE booking_lines
                SET reserved_qty = reserved_qty - @delta,
                    transferred_qty = transferred_qty + @delta
                WHERE id = @id AND reserved_qty >= @delta
                """, new { delta, id = line.FromBookingLineId }, tx, cancellationToken: ct));
            if (affected == 0)
                throw new ValidationAppException("validation.transfer_quantity_exceeds");
        }
        else
        {
            var inc = -delta;
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE booking_lines
                SET reserved_qty = reserved_qty + @inc,
                    transferred_qty = transferred_qty - @inc
                WHERE id = @id
                """, new { inc, id = line.FromBookingLineId }, tx, cancellationToken: ct));
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_lines
            SET quantity = @qty, reserved_qty = @qty, transferred_qty = -@qty,
                net_amount = @net, tax_amount = @tax, total_amount = @amount
            WHERE id = @id
            """, new
        {
            qty = newQty, net = value.Net, tax = value.Tax, amount = value.Value,
            id = targetLineId
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings SET total_amount = COALESCE(
                (SELECT SUM(total_amount) FROM booking_lines WHERE booking_id = @b), 0)
            WHERE id = @b
            """, new { b = targetBookingId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE service_transfer_lines
            SET quantity = @qty, amount = @amount, net_amount = @net, tax_amount = @tax,
                paid_amount = @amount, cash_paid_amount = @cash,
                target_booking_line_id = @targetLineId
            WHERE id = @id
            """, new
        {
            qty = newQty, amount = value.Value, net = value.Net, tax = value.Tax, cash,
            targetLineId, id = transferLineId
        }, tx, cancellationToken: ct));

        if (allocation.Id != Guid.Empty)
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE service_transfer_paid_allocations
                SET transfer_value = @amount, paid_amount = @amount,
                    cash_paid_amount = @cash, target_booking_line_id = @targetLineId
                WHERE id = @allocationId
                """, new
            {
                amount = value.Value, cash, targetLineId, allocationId = allocation.Id
            }, tx, cancellationToken: ct));
        else
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO service_transfer_paid_allocations
                    (transfer_line_id, source_booking_id, target_booking_id,
                     source_booking_line_id, target_booking_line_id, transfer_value,
                     paid_amount, cash_paid_amount)
                VALUES (@id, @sourceBookingId, @targetBookingId, @fromLineId,
                        @targetLineId, @amount, @amount, @cash)
                """, new
            {
                id = transferLineId, sourceBookingId = line.SourceBookingId,
                targetBookingId, fromLineId = line.FromBookingLineId, targetLineId,
                amount = value.Value, cash
            }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE service_transfers
            SET total_quantity = COALESCE(
                    (SELECT SUM(quantity) FROM service_transfer_lines WHERE transfer_id = @t), 0),
                total_amount = COALESCE(
                    (SELECT SUM(amount) FROM service_transfer_lines WHERE transfer_id = @t), 0)
            WHERE id = @t AND status = 'draft'
            """, new { t = line.TransferId }, tx, cancellationToken: ct));
    }
}
