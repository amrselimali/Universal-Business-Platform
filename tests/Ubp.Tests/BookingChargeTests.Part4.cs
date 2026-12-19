using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

public sealed partial class BookingChargeTests
{
    private async Task UpdateLineAsync(Fixture f, string sql)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, new { id = f.BookingLineId });
    }

    [Fact]
    public async Task Treatment_line_fully_executed_unpaid_cap_equals_full_due()
    {
        // حالة الصورة: منفذ بالكامل، مسدد صفر، مستحق كامل — السطر علاجي.
        var f = await SetupAsync("TRT1");
        await UpdateLineAsync(f,
            "UPDATE booking_lines SET delivered_qty = 5, operation_type = 'treatment' " +
            "WHERE id = @id");

        var info = await _db.BookingCharges().GetChargeableAsync(
            await _db.AdminActorAsync(), f.Branch, f.BookingId);
        Assert.Equal(500, info.ExecutedValue);
        Assert.Equal(0, info.PaidAmount);
        Assert.Equal(500, info.RemainingDue);
        Assert.Equal(500, info.CapAmount);

        await Assert.ThrowsAsync<ValidationAppException>(() => ChargeAsync(f, 501));
        await ChargeAsync(f, 500, type: EmployeeChargeTypes.Treatment);
        Assert.Equal(0, await RemainingAsync(f));
    }

    [Fact]
    public async Task Transferred_out_line_is_not_executed_value_and_legacy_due_remains_until_repair()
    {
        // التحويل الصادر وحده ليس تنفيذًا — 0315؛ وبلا تخصيص إصلاح يبقى
        // مستحق الأصلية القديم ظاهرًا حتى إصلاح التحويل، فلا يختفي بصمت.
        var f = await SetupAsync("TRF1");
        await UpdateLineAsync(f,
            "UPDATE booking_lines SET delivered_qty = 0, transferred_qty = 5 WHERE id = @id");

        var info = await _db.BookingCharges().GetChargeableAsync(
            await _db.AdminActorAsync(), f.Branch, f.BookingId);
        Assert.Equal(0, info.ExecutedValue);
        Assert.Equal(500, info.RemainingDue);
        Assert.Equal(500, info.CapAmount);

        await Assert.ThrowsAsync<ValidationAppException>(() => ChargeAsync(f, 501));
        await ChargeAsync(f, 500);
        Assert.Equal(0, await RemainingAsync(f));
    }

    [Fact]
    public async Task Unexecuted_booking_charges_full_due_and_partial_for_both_kinds()
    {
        // غير منفذ إطلاقًا: يُحمَّل بكامل مستحقه، والجزئي مقبول موظفًا وحسابًا.
        var f = await SetupAsync("UNX1");
        await UpdateLineAsync(f,
            "UPDATE booking_lines SET delivered_qty = 0 WHERE id = @id");

        var info = await _db.BookingCharges().GetChargeableAsync(
            await _db.AdminActorAsync(), f.Branch, f.BookingId);
        Assert.Equal(0, info.ExecutedValue);
        Assert.Equal(500, info.RemainingDue);
        Assert.Equal(500, info.CapAmount);

        await Assert.ThrowsAsync<ValidationAppException>(() => ChargeAsync(f, 501));
        await ChargeAsync(f, 125);
        Assert.Equal(375, await RemainingAsync(f));
        await ChargeAsync(f, 375, kind: BookingChargeKinds.Account);
        Assert.Equal(0, await RemainingAsync(f));
    }

    [Fact]
    public async Task Settled_part_is_not_charged_twice()
    {
        // منفذ 3 ومسوّى 2 بقيمة 200: قيمة المنفذ 500 والمتبقي 300 ⇒ السقف 300.
        var f = await SetupAsync("SET1");
        await UpdateLineAsync(f,
            "UPDATE booking_lines SET settled_qty = 2 WHERE id = @id");
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE bookings SET settled_amount = 200 WHERE id = @id",
                new { id = f.BookingId });

        var info = await _db.BookingCharges().GetChargeableAsync(
            await _db.AdminActorAsync(), f.Branch, f.BookingId);
        Assert.Equal(500, info.ExecutedValue);
        Assert.Equal(300, info.RemainingDue);
        Assert.Equal(300, info.CapAmount);

        await Assert.ThrowsAsync<ValidationAppException>(() => ChargeAsync(f, 301));
        await ChargeAsync(f, 300);
        Assert.Equal(0, await RemainingAsync(f));
    }
}
