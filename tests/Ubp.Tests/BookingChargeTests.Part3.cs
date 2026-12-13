using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// التحميل الجماعي من حوار تحصيل الخدمات المحجوزة بنقطة البيع: تحميل لكل حجز
/// بمبلغه المدخل بمعاملة واحدة، وصلاحيتا التحميل على شاشة نقطة البيع وحدها.
/// </summary>
public sealed partial class BookingChargeTests
{
    /// <summary>حجز ثانٍ لنفس العميل والفرع والخدمة، منفذ منه 3 كالأول.</summary>
    private async Task<Guid> SecondBookingAsync(Fixture f)
    {
        var actor = await _db.AdminActorAsync();
        Guid itemId, unitId, warehouseId;
        await using (var connection = await _db.Factory.OpenAsync())
        {
            var row = await connection.QuerySingleAsync<(Guid Item, Guid Unit, Guid Wh)>(
                """
                SELECT item_id, unit_id, warehouse_id FROM booking_lines
                WHERE booking_id = @id LIMIT 1
                """, new { id = f.BookingId });
            (itemId, unitId, warehouseId) = row;
        }
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = f.Branch, BookingDate = DateTime.Today.AddDays(-4),
            CustomerId = f.CustomerId,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = itemId, UnitId = unitId, WarehouseId = warehouseId,
                    Quantity = 5, UnitPrice = 100
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET delivered_qty = 3 WHERE booking_id = @id",
                new { id = booking.Id });
        return booking.Id;
    }

    private BookingChargeInput BatchInput(Fixture f, Guid bookingId, decimal amount) => new()
    {
        BranchId = f.Branch, BookingId = bookingId,
        ChargeKind = BookingChargeKinds.Employee, EmployeeId = f.EmployeeId,
        EmployeeChargeType = EmployeeChargeTypes.EmployeeSessions,
        Amount = amount, DocDate = DateTime.Today
    };

    [Fact]
    public async Task Batch_charge_creates_one_charge_per_booking_with_entered_amounts()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("BATCH1");
        var second = await SecondBookingAsync(f);

        var charges = await _db.BookingCharges().CreateBatchAsync(actor, new[]
        {
            BatchInput(f, f.BookingId, 100), BatchInput(f, second, 150)
        });

        Assert.Equal(2, charges.Count);
        Assert.Equal(250, charges.Sum(c => c.Amount));
        Assert.All(charges, c => Assert.Equal(f.ShiftId, c.ShiftId));
        Assert.Equal(400, await RemainingAsync(f));
        Assert.Equal(350, await ScalarAsync<decimal>(
            "SELECT remaining_amount FROM v_customer_booking_balances WHERE booking_id = @id",
            new { id = second }));
        // بلا أي سطر دفع خزينة: سطرا السداد مصدرهما التحميل وحده.
        Assert.Equal(2, await ScalarAsync<int>("""
            SELECT count(*)::int FROM booking_payments
            WHERE booking_charge_id IS NOT NULL AND voucher_id IS NULL
              AND booking_id IN (@a, @b)
            """, new { a = f.BookingId, b = second }));
    }

    [Fact]
    public async Task Batch_charge_over_cap_on_one_booking_creates_nothing_and_names_it()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("BATCH2");
        var second = await SecondBookingAsync(f);
        var secondNo = await ScalarAsync<string>(
            "SELECT doc_no FROM bookings WHERE id = @id", new { id = second });

        // الثاني متبقيه المستحق 500 والمطلوب 501: رفض يسميه، والأول لا يُنشأ له تحميل.
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingCharges().CreateBatchAsync(actor, new[]
            {
                BatchInput(f, f.BookingId, 100), BatchInput(f, second, 501)
            }));
        Assert.Equal("validation.booking_charge_exceeds_due", ex.Code);
        Assert.Equal(secondNo, ex.Args["booking"]);
        Assert.Equal(0, await ScalarAsync<int>("""
            SELECT count(*)::int FROM booking_charges WHERE booking_id IN (@a, @b)
            """, new { a = f.BookingId, b = second }));
        Assert.Equal(500, await RemainingAsync(f));
    }

    [Fact]
    public void Charge_actions_are_registered_on_pos_terminal_only()
    {
        var pos = AppRegistry.ByCode[ScreenCodes.PosTerminal].Actions.Select(a => a.Code);
        Assert.Contains(ActionCodes.ChargeToEmployee, pos);
        Assert.Contains(ActionCodes.ChargeToAccount, pos);
        foreach (var screen in new[] { ScreenCodes.Reservations,
                                       ScreenCodes.SalesDueCollections })
        {
            var actions = AppRegistry.ByCode[screen].Actions.Select(a => a.Code);
            Assert.DoesNotContain(ActionCodes.ChargeToEmployee, actions);
            Assert.DoesNotContain(ActionCodes.ChargeToAccount, actions);
        }
    }

    [Fact]
    public async Task Charge_permissions_live_on_pos_terminal_only()
    {
        var f = await SetupAsync("BATCH3");
        // منح على الخدمات المحجوزة لم يعد يكفي.
        var reservationsGrant = await GrantedActorAsync(f, "B3R", ScreenCodes.Reservations,
            ActionCodes.ChargeToEmployee);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            ChargeAsync(f, 50, actor: reservationsGrant));
        // ومنح نقطة البيع يكفي.
        var posGrant = await GrantedActorAsync(f, "B3P", ScreenCodes.PosTerminal,
            ActionCodes.ChargeToEmployee);
        var charge = await ChargeAsync(f, 50, actor: posGrant);
        Assert.Equal(BookingChargeKinds.Employee, charge.ChargeKind);
    }
}
