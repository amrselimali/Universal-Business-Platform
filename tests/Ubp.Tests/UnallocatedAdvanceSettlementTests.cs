using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// دفعة مقدمة غير مخصصة في تسوية العميلة (0361): بند مستقل لفرع
/// التسوية، استخدام في خدمة جديدة مع تأجيل الفرق، واسترداد نقدي
/// جزئي بسند صرف شفت مفتوح يعيده إلغاؤه، ولا استخدام مزدوج.
/// </summary>
public sealed class UnallocatedAdvanceSettlementTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public UnallocatedAdvanceSettlementTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Partner Customer, Item Service,
        Guid TreasuryId, Guid MethodId, Guid ShiftId, Dictionary<string, Account> Chart);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.CustomerAdvances, chart["1110"].Id);
        var branch = await _db.CreateBranchAsync("UAS-B" + suffix, "فرع تسوية الدفعة " + suffix);
        await _db.CreateWarehouseAsync("UAS-W" + suffix, "مخزن تسوية الدفعة " + suffix, branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "UAS-U" + suffix, NameAr = "وحدة تسوية الدفعة " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "UAS-SV" + suffix, NameAr = "خدمة تسوية الدفعة " + suffix,
            ItemType = "SERVICE", BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "UAS-C" + suffix, NameAr = "عميلة تسوية الدفعة " + suffix });
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "UAS-T" + suffix, NameAr = "خزينة تسوية الدفعة " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { BranchId = branch, NormalShift = true });
        await _db.BookingCollections().CollectUnallocatedAdvanceAsync(actor,
            new AdvancePaymentInput
            {
                BranchId = branch, CustomerId = customer.Id, TreasuryId = treasuryId,
                TreasuryMethodId = methodId, Amount = 500
            });
        return new Fixture(branch, customer, service, treasuryId, methodId, shift.Id, chart);
    }

    private async Task<decimal> BalanceAsync(Fixture f) =>
        await _db.BookingCollections().UnallocatedAdvanceBalanceAsync(
            await _db.AdminActorAsync(), f.Branch, f.Customer.Id);

    [Fact]
    public async Task Sheet_shows_balance_and_new_booking_uses_it_with_deferred_difference()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("1");
        var sheet = await _db.BookingSettlements().GetSheetAsync(actor, f.Branch, f.Customer.Id);
        Assert.NotNull(sheet);
        Assert.Equal(500m, sheet!.UnallocatedAdvanceAmount);
        Assert.Empty(sheet.Lines);
        Assert.True(sheet.CanUseUnallocatedAdvance);
        Assert.True(sheet.CanRefundUnallocatedAdvance);

        BookingSettlementInput Input(decimal use) => new()
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id,
            SettlementType = BookingSettlementTypes.NewBooking,
            DeferDifference = true, UnallocatedAdvanceUseAmount = use,
            NewBookingLines = { new NewBookingLineInput
            {
                ItemId = f.Service.Id, UnitId = f.Service.BaseUnitId,
                Quantity = 1, UnitPrice = 800
            } }
        };
        // أكثر من فرق الخدمة الجديدة يُرفض ولا يستهلك شيئاً.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingSettlements().SettleAsync(actor, Input(900)));
        Assert.Equal(500m, await BalanceAsync(f));

        var result = await _db.BookingSettlements().SettleAsync(actor, Input(300));
        Assert.Equal(300m, result.UnallocatedAdvanceUseAmount);
        Assert.Equal(200m, await BalanceAsync(f));
        var outstanding = await _db.BookingCollections()
            .ListOutstandingAsync(actor, f.Branch, f.Customer.Id);
        Assert.Equal(500m, Assert.Single(outstanding).RemainingAmount);
    }

    [Fact]
    public async Task Refund_partial_cancel_restores_and_posting_debits_customer_advances()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("2");
        UnallocatedAdvanceRefundInput Input(decimal amount) => new()
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id,
            TreasuryId = f.TreasuryId, Amount = amount
        };
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingSettlements().RefundUnallocatedAdvanceAsync(actor, Input(501)));
        Assert.Equal(500m, await BalanceAsync(f));

        var refund = await _db.BookingSettlements()
            .RefundUnallocatedAdvanceAsync(actor, Input(200));
        Assert.Equal(300m, refund.RemainingBalance);
        Assert.Equal(300m, await BalanceAsync(f));
        var voucher = await _db.TreasuryRepo.GetVoucherAsync(refund.VoucherId);
        Assert.NotNull(voucher);
        Assert.Equal(VoucherTypes.Payment, voucher!.VoucherType);
        Assert.Equal(VoucherStatuses.Draft, voucher.Status);
        Assert.Equal(f.ShiftId, voucher.ShiftId);

        // إلغاء سند الصرف المسودة يعيد الرصيد كاملاً.
        Assert.True(await _db.TreasuryRepo.CancelVoucherAsync(refund.VoucherId));
        Assert.Equal(500m, await BalanceAsync(f));

        // استرداد جديد وترحيله: مدين دفعات العملاء المقدمة مقابل الخزينة.
        var posted = await _db.BookingSettlements()
            .RefundUnallocatedAdvanceAsync(actor, Input(200));
        await _db.TreasuryRepo.PostVoucherAsync(posted.VoucherId, actor.UserId);
        Assert.Equal(300m, await BalanceAsync(f));
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var debitAccount = await connection.ExecuteScalarAsync<Guid>("""
            SELECT l.account_id FROM journal_entry_lines l
            JOIN vouchers v ON v.journal_entry_id = l.entry_id
            WHERE v.id = @id AND l.debit > 0
            """, new { id = posted.VoucherId });
        Assert.Equal(f.Chart["1110"].Id, debitAccount);
        var movement = await connection.QuerySingleAsync<(string Type, decimal Amount)>("""
            SELECT movement_type, amount FROM customer_unallocated_advance_movements
            WHERE voucher_id = @id AND status = 'active'
            """, new { id = posted.VoucherId });
        Assert.Equal("refund", movement.Type);
        Assert.Equal(-200m, movement.Amount);
    }
}
