using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تقرير حصر «الدفعات المقدمة غير المخصصة» (0362): سطر لكل سند
/// إيداع بالمخصص والمسترد والمتبقي، وفلاتر فرع وعميلة وفترة وحالة،
/// وكشف حركات العميلة والفرع بالإيداع والاستخدام والاسترداد.
/// </summary>
public sealed class UnallocatedAdvanceReportTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public UnallocatedAdvanceReportTests(TestDb db) => _db = db;

    [Fact]
    public async Task Report_row_and_movements_reconcile_deposit_use_and_refund()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.CustomerAdvances, chart["1110"].Id);
        var branch = await _db.CreateBranchAsync("UAR-B1", "فرع تقرير الدفعة");
        await _db.CreateWarehouseAsync("UAR-W1", "مخزن تقرير الدفعة", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "UAR-U1", NameAr = "وحدة تقرير الدفعة" });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "UAR-SV1", NameAr = "خدمة تقرير الدفعة",
            ItemType = "SERVICE", BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput>
                { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "UAR-C1", NameAr = "عميلة تقرير الدفعة" });
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "UAR-T1", NameAr = "خزينة تقرير الدفعة",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { BranchId = branch, NormalShift = true });

        await _db.BookingCollections().CollectUnallocatedAdvanceAsync(actor,
            new AdvancePaymentInput
            {
                BranchId = branch, CustomerId = customer.Id,
                TreasuryId = treasuryId, TreasuryMethodId = methodId, Amount = 500
            });
        await _db.BookingSettlements().SettleAsync(actor, new BookingSettlementInput
        {
            BranchId = branch, CustomerId = customer.Id,
            SettlementType = BookingSettlementTypes.NewBooking,
            DeferDifference = true, UnallocatedAdvanceUseAmount = 300,
            NewBookingLines = { new NewBookingLineInput
            {
                ItemId = service.Id, UnitId = service.BaseUnitId,
                Quantity = 1, UnitPrice = 800
            } }
        });
        await _db.BookingSettlements().RefundUnallocatedAdvanceAsync(actor,
            new UnallocatedAdvanceRefundInput
            {
                BranchId = branch, CustomerId = customer.Id,
                TreasuryId = treasuryId, Amount = 100
            });

        var today = DateOnly.FromDateTime(DateTime.Today);
        var rows = await _db.UnallocatedAdvanceReports().ListAsync(actor,
            new UnallocatedAdvanceReportFilter(today.AddDays(-1), today.AddDays(1),
                new[] { branch }, "عميلة تقرير", "draft"));
        var row = Assert.Single(rows);
        Assert.Equal(customer.Id, row.CustomerId);
        Assert.Equal(branch, row.BranchId);
        Assert.Equal(500m, row.NetAmount);
        Assert.Equal(300m, row.AllocatedAmount);
        Assert.Equal(100m, row.RefundedAmount);
        Assert.Equal(100m, row.RemainingAmount);
        Assert.Equal("draft", row.Status);

        // فلتر الحالة يستبعد السطر قبل الترحيل، وبعده يظهر برقم سند.
        Assert.Empty(await _db.UnallocatedAdvanceReports().ListAsync(actor,
            new UnallocatedAdvanceReportFilter(today.AddDays(-1), today.AddDays(1),
                new[] { branch }, "عميلة تقرير", "posted")));
        await _db.TreasuryRepo.PostVoucherAsync(row.VoucherId, actor.UserId);
        var posted = Assert.Single(await _db.UnallocatedAdvanceReports().ListAsync(actor,
            new UnallocatedAdvanceReportFilter(today.AddDays(-1), today.AddDays(1),
                new[] { branch }, "عميلة تقرير", "posted")));
        Assert.False(string.IsNullOrWhiteSpace(posted.VoucherNo));
        Assert.Equal(100m, posted.RemainingAmount);

        var movements = await _db.UnallocatedAdvanceReports()
            .MovementsAsync(actor, branch, customer.Id);
        Assert.Equal(new[] { "deposit", "allocation", "refund" },
            movements.Select(m => m.MovementType).ToArray());
        Assert.Equal(new[] { 500m, -300m, -100m },
            movements.Select(m => m.Amount).ToArray());
        Assert.All(movements, m =>
        {
            Assert.Equal("active", m.Status);
            Assert.False(string.IsNullOrWhiteSpace(m.UserName));
            Assert.False(string.IsNullOrWhiteSpace(m.ShiftCode));
        });
        Assert.Equal("خدمة تقرير الدفعة", movements[1].ServiceName);
        Assert.False(string.IsNullOrWhiteSpace(movements[1].BookingNo));
    }
}
