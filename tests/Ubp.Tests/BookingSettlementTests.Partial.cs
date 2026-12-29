using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// كمية التسوية الجزئية — 0373: تسوية كمية مختارة من المتبقية بنصيبها
/// التناسبي من المسدد، وبقاء الباقي على بنده بسعره ومستحقه بلا تغيير،
/// وتسوية الباقي بعدها بلا حساب النصيب مرتين.
/// </summary>
public sealed partial class BookingSettlementTests
{
    private async Task<Fixture> SetupPartialAsync(string suffix, decimal pay)
    {
        var f = await SetupAsync(suffix, pay);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        // 5 × 100 بلا تنفيذ: المتبقي كله 5.
        await connection.ExecuteAsync(
            "UPDATE booking_lines SET delivered_qty = 0, reserved_qty = 5 WHERE id = @id",
            new { id = f.LineId });
        return f;
    }

    private async Task<Guid> OtherServiceAsync(Fixture f, string suffix)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var unitId = await connection.ExecuteScalarAsync<Guid>(
            "SELECT base_unit_id FROM items WHERE id = @id", new { id = f.ServiceId });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "BS-OT" + suffix, NameAr = "خدمة أخرى " + suffix, ItemType = "SERVICE",
            BaseUnitId = unitId,
            Units = new List<ItemUnitInput>
                { new() { UnitId = unitId, ConversionFactor = 1 } }
        });
        return service.Id;
    }

    private async Task<BookingSettlementResult> SettlePartialToNewAsync(Fixture f,
        ActorContext actor, Guid otherServiceId, decimal qty, decimal newPrice,
        bool defer = false, decimal externalPrice = 100) =>
        await _db.BookingSettlements().SettleAsync(actor, new BookingSettlementInput
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id,
            TreasuryId = defer ? Guid.Empty : f.TreasuryId,
            SettlementType = BookingSettlementTypes.NewBooking,
            DeferDifference = defer,
            DocDate = DateTime.Today,
            NewBookingLines =
            {
                new NewBookingLineInput
                    { ItemId = otherServiceId, Quantity = 1, UnitPrice = newPrice }
            },
            Lines =
            {
                new BookingSettlementLineInput
                {
                    BookingId = f.Booking.Id, BookingLineId = f.LineId,
                    ExternalUnitPrice = externalPrice, SettlementQty = qty
                }
            }
        });

    private static async Task<(decimal Reserved, decimal Settled, decimal UnitPrice,
        decimal Due, decimal Uncollected)> LineStateAsync(Fixture f)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.QuerySingleAsync<(decimal, decimal, decimal, decimal,
            decimal)>("""
            SELECT l.reserved_qty, l.settled_qty, l.unit_price,
                   bal.remaining_amount, u.uncollected_value
            FROM booking_lines l
            JOIN v_customer_booking_balances bal ON bal.booking_id = l.booking_id
            JOIN v_customer_line_paid u ON u.booking_line_id = l.id
            WHERE l.id = @id
            """, new { id = f.LineId });
    }

    [Fact]
    public async Task Partial_one_of_five_fully_paid_collects_difference_and_keeps_four()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupPartialAsync("P150", pay: 500);
        var other = await OtherServiceAsync(f, "P150");

        // حاجزة 5×100 مدفوعة بالكامل، تسوية 1 إلى خدمة أخرى 150 بتحصيل 50.
        var result = await SettlePartialToNewAsync(f, actor, other, qty: 1, newPrice: 150);

        Assert.Equal(100, result.TotalRefund);
        Assert.Equal(1, result.TotalSettledQty);
        var state = await LineStateAsync(f);
        Assert.Equal(4, state.Reserved);
        Assert.Equal(1, state.Settled);
        Assert.Equal(100, state.UnitPrice);
        Assert.Equal(0, state.Due);
        Assert.Equal(0, state.Uncollected);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var cash = await connection.QuerySingleAsync<(decimal Amount, string Direction)>("""
            SELECT amount, direction FROM customer_account_settlement_cash_lines
            WHERE settlement_id = @id
            """, new { id = result.SettlementId });
        Assert.Equal(50, cash.Amount);
        Assert.Equal("collect", cash.Direction);
        var newBalance = await connection.QuerySingleAsync<(decimal Paid, decimal Due)>("""
            SELECT paid_amount, remaining_amount FROM v_customer_booking_balances
            WHERE booking_id = @id
            """, new { id = result.NewBookingId });
        Assert.Equal(150, newBalance.Paid);
        Assert.Equal(0, newBalance.Due);
        // لا إيراد بمجرد التسوية: لا إعادة تسعير ولا قيد إيراد.
        Assert.Equal(0, await connection.ExecuteScalarAsync<decimal>("""
            SELECT revenue_adjustment FROM customer_account_settlement_lines
            WHERE settlement_id = @id
            """, new { id = result.SettlementId }));

        // الشاشة تعرض الأربع الباقية بمجمعها 400 لتسوية لاحقة.
        var sheet = await _db.BookingSettlements().GetSheetAsync(actor, f.Branch,
            f.Customer.Id);
        var row = Assert.Single(sheet!.Lines, l => l.BookingLineId == f.LineId);
        Assert.Equal(4, row.RemainingQty);
        Assert.Equal(100, row.PriorSettledRefundAmount);
    }

    [Fact]
    public async Task Partial_with_deferred_difference_keeps_four_and_defers_fifty()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupPartialAsync("PDEF", pay: 500);
        var other = await OtherServiceAsync(f, "PDEF");

        var result = await SettlePartialToNewAsync(f, actor, other, qty: 1,
            newPrice: 150, defer: true);

        Assert.Equal(100, result.TotalRefund);
        Assert.Equal(Guid.Empty, result.VoucherId);
        var state = await LineStateAsync(f);
        Assert.Equal(4, state.Reserved);
        Assert.Equal(0, state.Due);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal(50, await connection.ExecuteScalarAsync<decimal>(
            "SELECT remaining_amount FROM v_customer_booking_balances WHERE booking_id=@id",
            new { id = result.NewBookingId }));
    }

    [Fact]
    public async Task Partial_to_cheaper_service_refunds_twenty_and_keeps_four()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupPartialAsync("P80", pay: 500);
        var other = await OtherServiceAsync(f, "P80");

        var result = await SettlePartialToNewAsync(f, actor, other, qty: 1, newPrice: 80);

        Assert.Equal(100, result.TotalRefund);
        var state = await LineStateAsync(f);
        Assert.Equal(4, state.Reserved);
        Assert.Equal(0, state.Due);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var cash = await connection.QuerySingleAsync<(decimal Amount, string Direction)>("""
            SELECT amount, direction FROM customer_account_settlement_cash_lines
            WHERE settlement_id = @id
            """, new { id = result.SettlementId });
        Assert.Equal(20, cash.Amount);
        Assert.Equal("refund", cash.Direction);
        Assert.Equal(0, await connection.ExecuteScalarAsync<decimal>(
            "SELECT remaining_amount FROM v_customer_booking_balances WHERE booking_id=@id",
            new { id = result.NewBookingId }));
    }

    [Fact]
    public async Task Partial_partially_paid_keeps_remaining_due_and_rest_settles_once()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupPartialAsync("PPAY", pay: 250);
        var other = await OtherServiceAsync(f, "PPAY");

        // نصيب الجلسة من المسدد 50، تحصيل فرق 100، ومستحق الأربع 200 كما هو.
        var result = await SettlePartialToNewAsync(f, actor, other, qty: 1, newPrice: 150);
        Assert.Equal(50, result.TotalRefund);
        var state = await LineStateAsync(f);
        Assert.Equal(4, state.Reserved);
        Assert.Equal(200, state.Due);
        Assert.Equal(200, state.Uncollected);

        // تسوية الأربع الباقية كلها بعدها: 200 فقط، فالمجموع 250 بلا ازدواج.
        var rest = await _db.BookingSettlements().SettleAsync(actor,
            new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id, TreasuryId = f.TreasuryId,
                DocDate = DateTime.Today,
                Lines =
                {
                    new BookingSettlementLineInput
                    {
                        BookingId = f.Booking.Id, BookingLineId = f.LineId,
                        ExternalUnitPrice = 100, SettlementQty = 4
                    }
                }
            });
        Assert.Equal(200, rest.TotalRefund);
        state = await LineStateAsync(f);
        Assert.Equal(0, state.Reserved);
        Assert.Equal(5, state.Settled);
        Assert.Equal(0, state.Due);
        Assert.Equal(0, state.Uncollected);
    }

    [Fact]
    public async Task Partial_unpaid_collects_full_new_price_and_keeps_due()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupPartialAsync("PUNP", pay: 0);
        var other = await OtherServiceAsync(f, "PUNP");

        var result = await SettlePartialToNewAsync(f, actor, other, qty: 1, newPrice: 150);

        Assert.Equal(0, result.TotalRefund);
        var state = await LineStateAsync(f);
        Assert.Equal(4, state.Reserved);
        Assert.Equal(400, state.Due);
        Assert.Equal(400, state.Uncollected);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal(150, await connection.ExecuteScalarAsync<decimal>("""
            SELECT amount FROM customer_account_settlement_cash_lines
            WHERE settlement_id = @id AND direction = 'collect'
            """, new { id = result.SettlementId }));
    }

    [Fact]
    public async Task Partial_quantity_above_remaining_and_zero_are_rejected()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupPartialAsync("PQV", pay: 500);
        var other = await OtherServiceAsync(f, "PQV");

        foreach (var qty in new[] { 6m, 0m, -1m })
        {
            var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
                SettlePartialToNewAsync(f, actor, other, qty: qty, newPrice: 150));
            Assert.Equal("validation.settlement_qty_invalid", ex.Code);
        }
        var state = await LineStateAsync(f);
        Assert.Equal(5, state.Reserved);
        Assert.Equal(0, state.Settled);
    }

    [Fact]
    public async Task Full_quantity_settlement_is_unchanged()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupPartialAsync("PFUL", pay: 500);
        var other = await OtherServiceAsync(f, "PFUL");

        var result = await SettlePartialToNewAsync(f, actor, other, qty: 5, newPrice: 150);

        Assert.Equal(500, result.TotalRefund);
        Assert.Equal(5, result.TotalSettledQty);
        var state = await LineStateAsync(f);
        Assert.Equal(0, state.Reserved);
        Assert.Equal(5, state.Settled);
        Assert.Equal(0, state.Due);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var cash = await connection.QuerySingleAsync<(decimal Amount, string Direction)>("""
            SELECT amount, direction FROM customer_account_settlement_cash_lines
            WHERE settlement_id = @id
            """, new { id = result.SettlementId });
        Assert.Equal(350, cash.Amount);
        Assert.Equal("refund", cash.Direction);
    }

    [Fact]
    public async Task Partial_with_executed_repricing_shares_adjustment_once()
    {
        var actor = await _db.AdminActorAsync();
        // منفذ 2 ومتبقي 3 ومدفوع 200 وسعر خارج العرض 50: مجمع الكل 100.
        var f = await SetupAsync("PEXE", pay: 200);

        var first = await _db.BookingSettlements().SettleAsync(actor,
            new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id, TreasuryId = f.TreasuryId,
                DocDate = DateTime.Today,
                Lines =
                {
                    new BookingSettlementLineInput
                    {
                        BookingId = f.Booking.Id, BookingLineId = f.LineId,
                        ExternalUnitPrice = 50, SettlementQty = 1
                    }
                }
            });
        Assert.Equal(33.33m, first.TotalRefund);
        var state = await LineStateAsync(f);
        Assert.Equal(2, state.Reserved);
        Assert.Equal(200, state.Due);

        // الباقي كله بعدها 66.67، فالمجموع 100 وإعادة التسعير -100 مرة واحدة.
        var rest = await _db.BookingSettlements().SettleAsync(actor,
            new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id, TreasuryId = f.TreasuryId,
                DocDate = DateTime.Today,
                Lines =
                {
                    new BookingSettlementLineInput
                    {
                        BookingId = f.Booking.Id, BookingLineId = f.LineId,
                        ExternalUnitPrice = 50, SettlementQty = 2
                    }
                }
            });
        Assert.Equal(66.67m, rest.TotalRefund);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal(-100, await connection.ExecuteScalarAsync<decimal>("""
            SELECT SUM(revenue_adjustment) FROM customer_account_settlement_lines
            WHERE booking_line_id = @id
            """, new { id = f.LineId }));
        state = await LineStateAsync(f);
        Assert.Equal(0, state.Reserved);
        Assert.Equal(0, state.Due);
        Assert.Equal(0, state.Uncollected);
    }

    [Fact]
    public async Task Partial_goods_settlement_releases_only_settled_stock_reservation()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupPartialAsync("PSTK", pay: 500);
        var other = await OtherServiceAsync(f, "PSTK");
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "UPDATE items SET item_type = 'GOODS' WHERE id = @id",
                new { id = f.ServiceId });
            await connection.ExecuteAsync("""
                INSERT INTO stock_balances (item_id, warehouse_id, on_hand, reserved_qty)
                VALUES (@itemId, @warehouseId, 5, 5)
                ON CONFLICT (item_id, warehouse_id)
                DO UPDATE SET on_hand = 5, reserved_qty = 5
                """, new { itemId = f.ServiceId, warehouseId = f.Warehouse });
        }

        await SettlePartialToNewAsync(f, actor, other, qty: 1, newPrice: 150);

        await using var verify = new NpgsqlConnection(TestDb.AdminConnection);
        await verify.OpenAsync();
        Assert.Equal(4, await verify.ExecuteScalarAsync<decimal>("""
            SELECT reserved_qty FROM stock_balances
            WHERE item_id = @itemId AND warehouse_id = @warehouseId
            """, new { itemId = f.ServiceId, warehouseId = f.Warehouse }));
    }

    [Fact]
    public async Task Partial_to_unallocated_advance_keeps_four()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupPartialAsync("PADV", pay: 500);

        var result = await _db.BookingSettlements().SettleAsync(actor,
            new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id,
                SettlementType = BookingSettlementTypes.UnallocatedAdvance,
                DocDate = DateTime.Today,
                Lines =
                {
                    new BookingSettlementLineInput
                    {
                        BookingId = f.Booking.Id, BookingLineId = f.LineId,
                        ExternalUnitPrice = 100, SettlementQty = 1
                    }
                }
            });

        Assert.Equal(100, result.TotalRefund);
        Assert.Equal(1, result.TotalSettledQty);
        var state = await LineStateAsync(f);
        Assert.Equal(4, state.Reserved);
        Assert.Equal(0, state.Due);
        var sheet = await _db.BookingSettlements().GetSheetAsync(actor, f.Branch,
            f.Customer.Id);
        Assert.Equal(100, sheet!.UnallocatedAdvanceAmount);
        Assert.Equal(4, Assert.Single(sheet.Lines).RemainingQty);
    }
}
