using Dapper;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تحصيلات مستحقة — المعيار على مستوى الحجز كله: قيمة منفذ/مستهلك كل سطور
/// الحجز (بمعيار «مستهلك» الخدمات المحجوزة) مقابل المدفوع + مبلغ التسوية،
/// وتحذير قص النتائج عند 500 سطر.
/// </summary>
public sealed partial class DueCollectionsTests
{
    /// <summary>سطر خدمة ثانٍ 5 × 100 في نفس الحجز فيصبح إجماليه 1000.</summary>
    private async Task<Guid> AddSecondLineAsync(Fixture f)
    {
        await using var connection = await _db.Factory.OpenAsync();
        var lineId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO booking_lines (booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, net_amount, total_amount)
            SELECT booking_id, 2, item_id, unit_id, warehouse_id, 5, 100, 500, 500
            FROM booking_lines WHERE id = @line RETURNING id
            """, new { line = f.BookingLineId });
        await connection.ExecuteAsync(
            "UPDATE bookings SET total_amount = 1000 WHERE id = @id",
            new { id = f.BookingId });
        return lineId;
    }

    private async Task ExecuteLineAsync(Fixture f, Guid lineId, DateTime date,
        decimal qty)
    {
        await using var connection = await _db.Factory.OpenAsync();
        var executionId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO booking_executions (branch_id, execution_date, booking_id, status)
            VALUES (@branch, @date::date, @booking, 'posted') RETURNING id
            """, new { branch = f.Branch, date, booking = f.BookingId });
        await connection.ExecuteAsync("""
            INSERT INTO booking_execution_lines
                (execution_id, booking_line_id, item_id, unit_id, quantity)
            VALUES (@execution, @line, @item, @unit, @qty)
            """, new
        {
            execution = executionId, line = lineId, item = f.ItemId,
            unit = f.UnitId, qty
        });
        await connection.ExecuteAsync(
            "UPDATE booking_lines SET delivered_qty = delivered_qty + @qty WHERE id = @line",
            new { qty, line = lineId });
    }

    [Fact]
    public async Task Two_services_both_executed_partially_paid_show_booking_due()
    {
        // خدمتان 500 + 500 منفذتان بالكامل، والمدفوع 600 ⇒ مستحق المنفذ 400.
        // بالمعيار القديم لكل سطر لم يكن يظهر أي سطر (500 ليست أكبر من 600).
        var f = await SetupAsync("5", deposit: 600m);
        var second = await AddSecondLineAsync(f);
        await ExecuteAsync(f, f.PurchaseDate, 5);
        await ExecuteLineAsync(f, second, f.PurchaseDate, 5);

        var rows = await ListAsync(f);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(1000m, row.CumulativeExecutedValue);
            Assert.Equal(400m, row.DueForExecuted);
            Assert.Equal(400m, row.RemainingDue);
        });

        var aggregated = await ListAsync(f, mode: DueCollectionViewMode.Aggregated);
        Assert.Equal(2, aggregated.Count);
        Assert.All(aggregated, row => Assert.Equal(400m, row.DueForExecuted));

        var anyRemaining = await ListAsync(f,
            criterion: DueCollectionCriterion.AnyRemainingDue);
        Assert.Equal(2, anyRemaining.Count);
        Assert.All(anyRemaining, row => Assert.Equal(400m, row.DueForExecuted));
    }

    [Fact]
    public async Task Transferred_and_settled_consumption_counts_without_double_settlement()
    {
        // جلسة منفذة 1 + محوَّل 2 + مسوّى 1 (تسوية 100) من 5 × 100:
        // المنفذ فعليًا 200 فقط (التحويل ليس تنفيذًا — 0315)، والمستحق
        // للمنفذ 200 − 0 مدفوع − 100 تسوية = 100، ومتبقي الحجز
        // 500 − 100 = 400 (التسوية لا تُحسب مرتين).
        var f = await SetupAsync("6", deposit: 0m);
        await ExecuteAsync(f, f.PurchaseDate, 1);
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

        var row = Assert.Single(await ListAsync(f));
        Assert.Equal(200m, row.CumulativeExecutedValue);
        Assert.Equal(100m, row.DueForExecuted);
        Assert.Equal(400m, row.RemainingDue);
    }

    [Fact]
    public async Task Truncation_flag_only_when_more_than_500_rows()
    {
        var f = await SetupAsync("7", deposit: 0m);
        await ExecuteAsync(f, f.PurchaseDate, 1);
        var actor = await _db.AdminActorAsync();
        var filter = new DueCollectionsFilter
        {
            BranchId = f.Branch, CustomerId = f.CustomerId
        };
        var small = await _db.SalesFinance().ListDueCollectionsAsync(actor, filter);
        Assert.False(small.IsTruncated);
        Assert.Single(small.Rows);

        // 500 جلسة إضافية لنفس السطر ⇒ 501 سطراً في وضع «لكل جلسة».
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync("""
                WITH ins AS (
                    INSERT INTO booking_executions (branch_id, execution_date, booking_id, status)
                    SELECT @branch, @date::date, @booking, 'posted'
                    FROM generate_series(1, 500) RETURNING id
                )
                INSERT INTO booking_execution_lines
                    (execution_id, booking_line_id, item_id, unit_id, quantity)
                SELECT id, @line, @item, @unit, 0.01 FROM ins
                """, new
            {
                branch = f.Branch, date = f.PurchaseDate, booking = f.BookingId,
                line = f.BookingLineId, item = f.ItemId, unit = f.UnitId
            });
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET delivered_qty = 5 WHERE id = @line",
                new { line = f.BookingLineId });
        }

        var big = await _db.SalesFinance().ListDueCollectionsAsync(actor, filter);
        Assert.True(big.IsTruncated);
        Assert.Equal(500, big.Rows.Count);
    }
}
