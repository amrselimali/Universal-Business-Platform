using Xunit;

namespace Ubp.Tests;

/// <summary>غير المحصل على أسطر حجز متعدد الأسطر يجمع إلى متبقي الحجز — 0316.</summary>
public sealed partial class ServiceTransferPaidBalanceTests
{
    [Fact]
    public async Task Multi_line_uncollected_sums_to_booking_remaining_after_transfer()
    {
        var f = await SetupAsync("LINEPAID", quantity: 5, unitPrice: 100, deposit: 1000);
        await ExecuteSqlAsync("""
            INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, discount_percent, net_amount,
                tax_amount, total_amount, reserved_qty, operation_type)
            SELECT gen_random_uuid(), booking_id, 2, item_id, unit_id, warehouse_id,
                   quantity, unit_price, discount_percent, net_amount, tax_amount,
                   total_amount, reserved_qty, operation_type
            FROM booking_lines WHERE id = @id;
            UPDATE bookings SET total_amount = 1000 WHERE id = @booking
            """, new { id = f.BookingLineId, booking = f.BookingId });

        await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 4);

        Assert.Equal((1000m, 600m, 0m), await BalanceAsync(f.BookingId));
        var uncollected = await ScalarAsync<decimal>(
            "SELECT COALESCE(SUM(uncollected_value), 0) FROM v_customer_line_paid " +
            "WHERE booking_id = @id", new { id = f.BookingId });
        var paid = await ScalarAsync<decimal>(
            "SELECT COALESCE(SUM(paid_amount), 0) FROM v_customer_line_paid " +
            "WHERE booking_id = @id", new { id = f.BookingId });
        Assert.Equal(0m, uncollected);
        Assert.Equal(600m, paid);
    }
}
