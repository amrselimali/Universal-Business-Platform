using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من SalesFinanceRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class SalesFinanceRepository
{
    private static async Task CancelReservationsAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, SettlementRow row, CancellationToken ct)
    {
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE stock_balances sb SET reserved_qty = GREATEST(sb.reserved_qty - l.reserved_qty, 0),
                updated_at = now()
            FROM booking_lines l
            WHERE l.booking_id = @bookingId AND l.reserved_qty > 0
              AND sb.item_id = l.item_id AND sb.warehouse_id = l.warehouse_id
            """, new { bookingId = row.BookingId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE booking_lines SET cancelled_qty = cancelled_qty + reserved_qty, " +
            "reserved_qty = 0 WHERE booking_id = @bookingId AND reserved_qty > 0",
            new { bookingId = row.BookingId }, tx, cancellationToken: ct));

        var delivered = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition(
            "SELECT COALESCE(SUM(delivered_qty), 0) FROM booking_lines WHERE booking_id = @bookingId",
            new { bookingId = row.BookingId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE bookings SET status = @status WHERE id = @bookingId",
            new { status = delivered > 0 ? BookingStatuses.PartiallyDelivered
                : BookingStatuses.Cancelled, bookingId = row.BookingId }, tx, cancellationToken: ct));
    }
}
