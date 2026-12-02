using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// مطابقة أرصدة الخزائن بين الشفت والأستاذ (مركز الترحيل والمطابقات — 0228):
/// رصيد الشفت = المعدود/المتوقع، ورصيد الأستاذ = القيود المرحّلة، والفرق يُفكَّك إلى
/// فرق أول المدة + حركة الشفت غير المرحّلة + فرق العدّ − القيود المرحّلة بعد الشفت.
/// </summary>
public sealed class TreasuryGlReconciliationTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public TreasuryGlReconciliationTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid TreasuryId, Guid MethodId, Guid CustomerId,
        Guid SupplierId, Guid CashAccount, Dictionary<string, Account> Chart, Guid ShiftId);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await TreasuryFixtures.MapDefaultsAsync(_db, actor, chart);

        var branch = await _db.CreateBranchAsync("REC-B-" + suffix, "فرع مطابقة " + suffix);
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "REC-T-" + suffix, NameAr = "خزينة مطابقة " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            FollowInShift = true
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);

        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "REC-C-" + suffix, NameAr = "عميل مطابقة " + suffix });
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier, new PartnerInput
        { Code = "REC-S-" + suffix, NameAr = "مورد مطابقة " + suffix });

        // أول المدة: رصيد مرحّل 100,000 على حساب الخزينة قبل فتح الشفت.
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 100000);

        var shiftId = (await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput
        { NormalShift = true, BranchId = branch })).Id;

        return new Fixture(branch, treasuryId, methodId, customer.Id, supplier.Id,
            chart["1101"].Id, chart, shiftId);
    }

    [Fact]
    public async Task Shift_balance_vs_gl_is_explained_by_unposted_movement_then_clears_on_review()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("1");
        var shifts = _db.TreasuryService();

        // تحصيل نقدي 150 داخل الشفت (قيده مسودة) + مصروف مسودة 100 (بلا قيد) ⇒ حركة 50.
        var receipt = await shifts.CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Receipt, BranchId = f.Branch, DocDate = DateTime.Today,
            PartyType = "C", PartyId = f.CustomerId, PartyName = "عميل مطابقة",
            TreasuryId = f.TreasuryId,
            Lines = { new VoucherLineInput { TreasuryMethodId = f.MethodId, Amount = 150 } }
        });
        await shifts.PostVoucherAsync(actor, receipt.Id);
        await _db.OperatingExpenses().CreateAsync(actor, new OperatingExpenseInput
        {
            BranchId = f.Branch, DocDate = DateTime.Today, SupplierId = f.SupplierId,
            TreasuryId = f.TreasuryId, TreasuryMethodId = f.MethodId,
            Lines =
            {
                new OperatingExpenseLineInput
                { AccountId = f.Chart["5300"].Id, Quantity = 1, UnitPrice = 100 }
            }
        });

        var rows = await shifts.ListShiftGlReconciliationAsync(actor, f.Branch);
        var row = Assert.Single(rows.Where(r => r.TreasuryId == f.TreasuryId));
        Assert.True(row.HasShift);
        Assert.Equal(100050m, row.ShiftBalance);   // 100,000 + حركة 50
        Assert.Equal(100000m, row.GlBalance);      // القيود المرحّلة فقط
        Assert.Equal(50m, row.Difference);

        var detail = await shifts.GetShiftGlReconciliationDetailAsync(actor, f.TreasuryId, f.Branch);
        Assert.Equal(0m, detail.OpeningGap);
        Assert.Equal(50m, detail.Movement);
        Assert.Equal(0m, detail.PostedInShift);
        Assert.Equal(50m, detail.UnpostedMovement);
        Assert.Equal(0m, detail.PostedAfterShift);
        Assert.Equal(0m, detail.CountVariance);
        Assert.Equal(0m, detail.Unexplained);
        // مصدرا الفرق: قيد تحصيل مسودة (+150) ومصروف مسودة (−100).
        Assert.Contains(detail.Items, i => i.Kind == "draft_entry" && i.Amount == 150m);
        Assert.Contains(detail.Items, i => i.Kind == "draft_expense" && i.Amount == -100m);

        // إغلاق بعدّ 100,050 (لا فرق عدّ) ثم اعتماد المراجعة ⇒ كل شيء يُرحّل.
        await shifts.CloseShiftAsync(actor, f.ShiftId, new List<ShiftCashCountInput>
        { new() { TreasuryId = f.TreasuryId, CountedCash = 100050 } });
        await shifts.ReviewShiftAsync(actor, f.ShiftId);

        var after = (await shifts.ListShiftGlReconciliationAsync(actor, f.Branch))
            .Single(r => r.TreasuryId == f.TreasuryId);
        Assert.Equal(100050m, after.ShiftBalance);
        Assert.Equal(100050m, after.GlBalance);
        Assert.Equal(0m, after.Difference);

        var afterDetail = await shifts.GetShiftGlReconciliationDetailAsync(actor, f.TreasuryId,
            f.Branch);
        Assert.Equal(0m, afterDetail.UnpostedMovement);
        Assert.Equal(0m, afterDetail.Unexplained);
    }

    /// <summary>
    /// قيد مُرحّل على حساب الخزينة **بعد** الشفت: يظهر كمكوّن (بإشارة سالبة) فيفسّر فرقًا
    /// حتى لو لم يكن هناك أي مسودة — ثم يبقى «غير المفسَّر» صفرًا.
    /// </summary>
    [Fact]
    public async Task Entries_posted_after_the_shift_are_shown_as_a_reason_with_zero_unexplained()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("2");
        var shifts = _db.TreasuryService();

        await shifts.CloseShiftAsync(actor, f.ShiftId, new List<ShiftCashCountInput>
        { new() { TreasuryId = f.TreasuryId, CountedCash = 100000 } });

        // حركة نقدية مرحّلة لاحقًا على حساب الخزينة (خارج نافذة الشفت).
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today, f.CashAccount,
            f.Chart["4100"].Id, 500);

        var row = (await shifts.ListShiftGlReconciliationAsync(actor, f.Branch))
            .Single(r => r.TreasuryId == f.TreasuryId);
        Assert.Equal(100000m, row.ShiftBalance);
        Assert.Equal(100500m, row.GlBalance);
        Assert.Equal(-500m, row.Difference);

        var detail = await shifts.GetShiftGlReconciliationDetailAsync(actor, f.TreasuryId, f.Branch);
        Assert.Equal(-500m, detail.PostedAfterShift);
        Assert.Equal(0m, detail.UnpostedMovement);
        Assert.Equal(0m, detail.Unexplained);
        Assert.Contains(detail.Items, i => i.Kind == "posted_after" && i.Amount == -500m);
    }
}
