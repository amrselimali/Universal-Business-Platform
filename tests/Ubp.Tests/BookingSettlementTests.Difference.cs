using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>تخصيص فرق تسوية شراء خدمة أخرى على الحجز الجديد — 0323.</summary>
public sealed partial class BookingSettlementTests
{
    [Fact]
    public async Task Collected_difference_is_allocated_to_the_new_booking()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupDifferenceAsync("ALLOC");
        // مستحق العميلة 2,000 والعرض 2,100 والفرق 100 محصّل.
        var result = await SettleDifferenceAsync(f, actor, offerPrice: 210);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var balance = await connection.QuerySingleAsync<(decimal Paid, decimal Due,
            decimal RemainingQty)>("""
            SELECT bal.paid_amount, bal.remaining_amount,
                   (SELECT SUM(reserved_qty) FROM booking_lines
                    WHERE booking_id = bal.booking_id)
            FROM v_customer_booking_balances bal WHERE bal.booking_id = @id
            """, new { id = result.NewBookingId });
        Assert.Equal(2100, balance.Paid);
        Assert.Equal(0, balance.Due);
        Assert.Equal(10, balance.RemainingQty);
        var payment = await connection.QuerySingleAsync<(Guid Voucher, decimal Amount,
            string Kind)>("""
            SELECT voucher_id, amount, allocation_kind FROM booking_payments
            WHERE booking_id = @id
            """, new { id = result.NewBookingId });
        Assert.Equal(result.VoucherId, payment.Voucher);
        Assert.Equal(100, payment.Amount);
        Assert.Equal("settlement_difference", payment.Kind);
        // لا إيصال ولا قيد مكرر: إيصال واحد وقيد واحد مصدره الإيصال.
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM vouchers WHERE id = @id",
            new { id = result.VoucherId }));
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>("""
            SELECT count(*)::int FROM journal_entries
            WHERE source_type = 'voucher' AND source_id = @id
            """, new { id = result.VoucherId }));
    }

    [Fact]
    public async Task Deferred_difference_is_not_allocated_and_stays_due()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupDifferenceAsync("DEFALLOC");
        var result = await SettleDifferenceAsync(f, actor, offerPrice: 210,
            defer: true, withTreasury: false);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal(100, await connection.ExecuteScalarAsync<decimal>(
            "SELECT remaining_amount FROM v_customer_booking_balances WHERE booking_id=@id",
            new { id = result.NewBookingId }));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM booking_payments WHERE booking_id=@id",
            new { id = result.NewBookingId }));
    }

    [Fact]
    public async Task Equal_and_smaller_offers_create_no_difference_allocation()
    {
        var actor = await _db.AdminActorAsync();
        var equal = await SetupDifferenceAsync("EQUAL");
        var equalResult = await SettleDifferenceAsync(equal, actor, offerPrice: 200,
            withTreasury: false);
        var smaller = await SetupDifferenceAsync("SMALL");
        var smallerResult = await SettleDifferenceAsync(smaller, actor, offerPrice: 150);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        foreach (var id in new[] { equalResult.NewBookingId, smallerResult.NewBookingId })
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*)::int FROM booking_payments WHERE booking_id=@id",
                new { id }));
        Assert.Equal(Guid.Empty, equalResult.VoucherId);
        // الأصغر: رد 500 للعميلة بسطر refund لا تخصيص على الحجز الجديد.
        var cash = await connection.QuerySingleAsync<(decimal Amount, string Direction)>(
            "SELECT amount, direction FROM customer_account_settlement_cash_lines WHERE settlement_id=@id",
            new { id = smallerResult.SettlementId });
        Assert.Equal(500, cash.Amount);
        Assert.Equal("refund", cash.Direction);
    }

    [Fact]
    public async Task Repair_allocates_old_difference_once_and_refreshes_closed_shift()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupDifferenceAsync("REPAIR");
        var result = await SettleDifferenceAsync(f, actor, offerPrice: 210);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        // محاكاة الحالة القديمة قبل 0323: تحصيل قائم بلا تخصيص.
        await connection.ExecuteAsync(
            "DELETE FROM booking_payments WHERE booking_id=@id",
            new { id = result.NewBookingId });
        var shiftId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO cashier_shifts
                (id, branch_id, treasury_id, user_id, code, opened_at, closed_at,
                 status, closed_by)
            VALUES (@id, @branch, @treasury, @user, 'DIFF-REPAIR',
                    now() - interval '1 hour', now() + interval '1 hour',
                    'closed', @user)
            """, new { id = shiftId, branch = f.Branch, treasury = f.TreasuryId,
                user = actor.UserId });

        var preview = await _db.BookingSettlements()
            .PreviewDifferenceRepairAsync(actor, f.Branch);
        var row = Assert.Single(preview, r => r.SettlementId == result.SettlementId);
        Assert.True(row.IsEligible);
        Assert.Equal(2100, row.OfferTotal);
        Assert.Equal(2000, row.DepositAmount);
        Assert.Equal(100, row.CollectedDifference);
        Assert.Equal(100, row.DueBefore);
        Assert.Equal(0, row.DueAfter);

        var applied = await _db.BookingSettlements().ApplyDifferenceRepairAsync(
            actor, f.Branch, new[] { result.SettlementId });
        Assert.Equal(1, applied.AllocationsCreated);
        Assert.Equal(100, applied.AllocatedAmount);
        Assert.Equal(0, await connection.ExecuteScalarAsync<decimal>(
            "SELECT remaining_amount FROM v_customer_booking_balances WHERE booking_id=@id",
            new { id = result.NewBookingId }));
        // لقطة رصيد الشفت المغلق جيل إصلاح جديد بمستحق صفر.
        Assert.Equal(0, await connection.ExecuteScalarAsync<decimal>("""
            SELECT total_unpaid FROM shift_customer_balance_snapshots
            WHERE shift_id=@shift AND customer_id=@customer AND is_current
              AND source='repair'
            """, new { shift = shiftId, customer = f.Customer.Id }));

        var second = await _db.BookingSettlements().ApplyDifferenceRepairAsync(
            actor, f.Branch, new[] { result.SettlementId });
        Assert.Equal(0, second.AllocationsCreated);
        Assert.Equal(1, second.Exceptions);
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM booking_payments WHERE booking_id=@id",
            new { id = result.NewBookingId }));
    }

    private Task<BookingSettlementResult> SettleDifferenceAsync(Fixture f,
        ActorContext actor, decimal offerPrice, bool defer = false,
        bool withTreasury = true) =>
        _db.BookingSettlements().SettleAsync(actor, new BookingSettlementInput
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id,
            TreasuryId = withTreasury ? f.TreasuryId : Guid.Empty,
            SettlementType = BookingSettlementTypes.NewBooking,
            DeferDifference = defer,
            NewBookingLines =
            {
                new NewBookingLineInput
                {
                    ItemId = f.ServiceId, Quantity = 10, UnitPrice = offerPrice
                }
            },
            DocDate = DateTime.Today,
            Lines =
            {
                new BookingSettlementLineInput
                {
                    BookingId = f.Booking.Id, BookingLineId = f.LineId,
                    ExternalUnitPrice = 1000
                }
            }
        });

    /// <summary>حجز 10×500، منفذ 2، محصّل 4,000: المستحق عند التسوية 2,000.</summary>
    private async Task<Fixture> SetupDifferenceAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BD-B" + suffix, "فرع الفرق " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("BD-W" + suffix,
            "مخزن الفرق " + suffix, branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "BD-U" + suffix, NameAr = "وحدة الفرق " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "BD-SV" + suffix, NameAr = "خدمة الفرق " + suffix,
            ItemType = "SERVICE", BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput>
                { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput
            {
                Code = "BD-C" + suffix, NameAr = "عميلة الفرق " + suffix,
                Phone = "01000000000"
            });
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = service.Id, UnitId = service.BaseUnitId,
                    WarehouseId = warehouse, Quantity = 10, UnitPrice = 500
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId,
            reserveStock: false);
        Guid lineId;
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET delivered_qty=2, reserved_qty=8 WHERE booking_id=@id",
                new { id = booking.Id });
            lineId = await connection.ExecuteScalarAsync<Guid>(
                "SELECT id FROM booking_lines WHERE booking_id=@id",
                new { id = booking.Id });
        }
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "BD-T" + suffix,
            NameAr = "خزينة الفرق " + suffix, TreasuryType = TreasuryTypes.Cash,
            AccountId = chart["1101"].Id
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        await _db.BookingCollections().CollectAsync(actor, new BookingCollectionInput
        {
            BranchId = branch, CustomerId = customer.Id, TreasuryId = treasuryId,
            DocDate = DateTime.Today,
            Lines =
            {
                new BookingCollectionLineInput { BookingId = booking.Id, Amount = 4000 }
            },
            Payments =
            {
                new PosPaymentInput
                {
                    TreasuryId = treasuryId, TreasuryMethodId = methodId, Amount = 4000
                }
            }
        });
        return new Fixture(branch, warehouse, customer, booking, lineId, treasuryId,
            methodId, service.Id);
    }
}
