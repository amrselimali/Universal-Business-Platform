using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// قاعدة صاحب المشروع (فورى 2): خزينة بلا عدّ سابق في الفرع يبقى
/// رصيدها الافتتاحي عند فتح الشفت صفراً، لا وراثة من رصيد حساب
/// الأستاذ، وخزينتان على نفس الحساب عادي بلا منع. وخزينة لها عدّ
/// سابق تفتح بآخر عدّ. الحارس وفحص النقدية بنفس القاعدة.
/// </summary>
public sealed class ShiftOpeningNoCountTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public ShiftOpeningNoCountTests(TestDb db) => _db = db;

    [Fact]
    public async Task New_treasury_on_shared_account_opens_at_zero()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var service = _db.TreasuryService();
        var branch = await _db.CreateBranchAsync("FWR-B", "مدينة نصر فورى");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "FWR-S", NameAr = "مورد فورى" });

        // فورى الأصلية على حسابها، وعلى الحساب حركة مرحّلة 19,061.73.
        var fawry = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(fawry, new TreasuryInput
        {
            BranchId = branch, Code = "FWR-1", NameAr = "فورى",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today,
            chart["1101"].Id, chart["4100"].Id, 19061.73m);

        // شفت سابق عدّ فورى 19,161.89.
        var first = await service.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await service.CloseShiftAsync(actor, first.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = fawry, CountedCash = 19161.89m } });

        // فورى 2 جديدة على نفس الحساب وبلا عدّ سابق: تُنشأ عادي.
        var fawry2 = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(fawry2, new TreasuryInput
        {
            BranchId = branch, Code = "FWR-2", NameAr = "ماكينة فورى 2",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            OpeningBalance = 0
        }, actor.UserId);
        var method2 = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(method2, new TreasuryMethodInput
        { TreasuryId = fawry2, Code = "CASH", NameAr = "نقدي" }, actor.UserId);

        // حوار فتح الشفت: فورى بآخر عدّ، وفورى 2 صفر لا 19,061.73.
        var balances = await service.GetOpeningBalancesAsync(actor, branch);
        Assert.Equal(19161.89m, balances.Treasuries
            .Single(t => t.TreasuryId == fawry).PostedBalance);
        Assert.Equal(0m, balances.Treasuries
            .Single(t => t.TreasuryId == fawry2).PostedBalance);

        // فحص النقدية بلا شفت: فورى 2 أول مدتها ومتاحها صفر.
        var check = (await service.CheckCashAvailabilityAsync(actor))
            .Single(b => b.BranchId == branch).Treasuries
            .Single(t => t.TreasuryId == fawry2);
        Assert.False(check.HasOpenShift);
        Assert.Equal(0m, check.Opening);
        Assert.Equal(0m, check.Available);

        // فتح الشفت: تقريره يبدأ فورى 2 من صفر، والحارس لا يصرف منها.
        var shift = await service.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        var report = await service.GetShiftReportAsync(actor, shift.Id);
        Assert.Equal(19161.89m, report.CashCounts
            .Single(c => c.TreasuryId == fawry).OpeningCash);
        Assert.Equal(0m, report.CashCounts
            .Single(c => c.TreasuryId == fawry2).OpeningCash);

        var openCheck = (await service.CheckCashAvailabilityAsync(actor))
            .Single(b => b.BranchId == branch).Treasuries
            .Single(t => t.TreasuryId == fawry2);
        Assert.True(openCheck.HasOpenShift);
        Assert.Equal(0m, openCheck.Opening);
        Assert.Equal(0m, openCheck.Available);

        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, new OperatingExpenseInput
            {
                BranchId = branch, DocDate = DateTime.Today,
                SupplierId = supplier.Id, TreasuryId = fawry2,
                TreasuryMethodId = method2,
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        AccountId = chart["5300"].Id, Description = "مصروف فورى 2",
                        Quantity = 1, UnitPrice = 100
                    }
                }
            }));

        // بعد عدّ فورى 2 في إقفال، الشفت التالي يفتح بآخر عدّ لها.
        await service.CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>
            {
                new() { TreasuryId = fawry, CountedCash = 19161.89m },
                new() { TreasuryId = fawry2, CountedCash = 500m }
            });
        var next = await service.GetOpeningBalancesAsync(actor, branch);
        Assert.Equal(500m, next.Treasuries
            .Single(t => t.TreasuryId == fawry2).PostedBalance);
    }
}
