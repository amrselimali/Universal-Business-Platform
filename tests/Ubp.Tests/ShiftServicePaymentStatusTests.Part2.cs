using Dapper;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تقرير الشفت — معيار «غير مسدد» على مستوى الحجز كله: قيمة منفذ/مستهلك كل
/// سطور الحجز بمعيار «مستهلك» الخدمات المحجوزة مقابل المدفوع + مبلغ التسوية.
/// </summary>
public sealed partial class ShiftServicePaymentStatusTests
{
    /// <summary>سطر خدمة ثانٍ 5 × 100 في نفس الحجز فيصبح إجماليه 1000.</summary>
    private async Task<Guid> AddSecondLineAsync(Guid bookingId, Guid firstLineId)
    {
        await using var connection = await _db.Factory.OpenAsync();
        var lineId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO booking_lines (booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, net_amount, total_amount)
            SELECT booking_id, 2, item_id, unit_id, warehouse_id, 5, 100, 500, 500
            FROM booking_lines WHERE id = @line RETURNING id
            """, new { line = firstLineId });
        await connection.ExecuteAsync(
            "UPDATE bookings SET total_amount = 1000 WHERE id = @id",
            new { id = bookingId });
        return lineId;
    }

    private async Task DeliverLineAsync(Guid lineId, decimal qty)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(
            "UPDATE booking_lines SET delivered_qty = @qty WHERE id = @line",
            new { qty, line = lineId });
    }

    [Fact]
    public async Task Executed_service_not_hidden_by_unexecuted_sibling_line()
    {
        // خدمة منفذة 500 وأخرى لم تُنفذ، والمدفوع 500: منفذ الحجز = المدفوع
        // فلا غير مسدد. وقبل السداد الخدمة المنفذة وحدها في القائمة بمستحقها.
        var f = await SetupAsync("3");
        var second = await AddSecondLineAsync(f.BookingId, f.BookingLineId);
        await DeliverLineAsync(f.BookingLineId, 5);

        var actor = await _db.AdminActorAsync();
        var svc = _db.TreasuryService();
        var report = await svc.GetShiftReportAsync(actor, f.ShiftId);
        var row = UnpaidRow(report, f.BookingLineId);
        Assert.Equal(500m, row.DueAmount);
        Assert.DoesNotContain(report.UnpaidServices,
            l => l.BookingLineId == second);

        await SetDepositAsync(_db, f.BookingId, 500);
        var paid = await svc.GetShiftReportAsync(actor, f.ShiftId);
        Assert.DoesNotContain(paid.UnpaidServices, l => l.BookingId == f.BookingId);
    }

    [Fact]
    public async Task Two_executed_services_due_shown_once_for_the_booking()
    {
        // خدمتان منفذتان 1000 والمدفوع 600 ⇒ مستحق المنفذ 400 يظهر مرة واحدة
        // على أول سطر مستهلك، لا مكرراً على السطرين.
        var f = await SetupAsync("4");
        var second = await AddSecondLineAsync(f.BookingId, f.BookingLineId);
        await DeliverLineAsync(f.BookingLineId, 5);
        await DeliverLineAsync(second, 5);
        await SetDepositAsync(_db, f.BookingId, 600);

        var actor = await _db.AdminActorAsync();
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var rows = report.UnpaidServices.Where(l => l.BookingId == f.BookingId).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(400m, rows.Sum(l => l.DueAmount));
    }

    [Fact]
    public async Task Transferred_and_settled_consumption_counts_without_double_settlement()
    {
        // محوَّل 2 + مسوّى 1 (تسوية 100) من 5 × 100 بلا تنفيذ مباشر:
        // المستهلك 300، والمستحق للمنفذ 300 − 0 − 100 تسوية = 200.
        var f = await SetupAsync("5");
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync("""
                UPDATE booking_lines SET transferred_qty = 2, settled_qty = 1
                WHERE id = @line
                """, new { line = f.BookingLineId });
            await connection.ExecuteAsync(
                "UPDATE bookings SET settled_amount = 100 WHERE id = @id",
                new { id = f.BookingId });
        }

        var actor = await _db.AdminActorAsync();
        var svc = _db.TreasuryService();
        var row = UnpaidRow(await svc.GetShiftReportAsync(actor, f.ShiftId),
            f.BookingLineId);
        Assert.Equal(200m, row.DueAmount);
        Assert.Equal(2m, row.RemainingQty);   // محجوز 5 − مستهلك 3

        // تسوية كاملة: المستهلك 500 والتسوية 500 ⇒ لا مستحق للمنفذ.
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync("""
                UPDATE booking_lines SET transferred_qty = 0, settled_qty = 5
                WHERE id = @line
                """, new { line = f.BookingLineId });
            await connection.ExecuteAsync(
                "UPDATE bookings SET settled_amount = 500 WHERE id = @id",
                new { id = f.BookingId });
        }
        var settled = await svc.GetShiftReportAsync(actor, f.ShiftId);
        Assert.DoesNotContain(settled.UnpaidServices,
            l => l.BookingLineId == f.BookingLineId);
    }
}
