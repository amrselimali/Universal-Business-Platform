using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0375 — خزينة «للمرتبات فقط»: مستبعدة من قوائم نقطة البيع والمصروفات
/// والسندات، وباقية في طرق صرف دورات المرتبات وشاشة الخزائن.
/// </summary>
public sealed class TreasuryPayrollOnlyTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public TreasuryPayrollOnlyTests(TestDb db) => _db = db;

    [Fact]
    public async Task Payroll_only_treasury_hidden_from_branch_lists_but_kept_for_payroll()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("PO-B-1", "فرع مرتبات فقط");

        var payrollTreasury = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(payrollTreasury, new TreasuryInput
        {
            BranchId = branch, Code = "PO-PAY", NameAr = "بنك المرتبات",
            TreasuryType = TreasuryTypes.Bank, AccountId = chart["1101"].Id,
            PayrollOnly = true
        }, actor.UserId);
        var normalTreasury = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(normalTreasury, new TreasuryInput
        {
            BranchId = branch, Code = "PO-CASH", NameAr = "نقدي عادي",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);

        // شاشة الخزائن تراها بالعلامة، والعادية بلا علامة (الافتراضي مطفأ).
        var all = await _db.TreasuryRepo.ListTreasuriesAsync(branch);
        Assert.True(all.First(t => t.Id == payrollTreasury).PayrollOnly);
        Assert.False(all.First(t => t.Id == normalTreasury).PayrollOnly);

        // قوائم نقطة البيع والمصروفات (Lookup) لا تراها ولا طريقتها.
        var lookup = _db.LookupService();
        var lookupTreasuries = await lookup.TreasuriesAsync(actor, branch);
        Assert.DoesNotContain(lookupTreasuries, t => t.Id == payrollTreasury);
        Assert.Contains(lookupTreasuries, t => t.Id == normalTreasury);
        var lookupMethods = await lookup.TreasuryMethodsAsync(actor, branch);
        Assert.DoesNotContain(lookupMethods, m => m.TreasuryId == payrollTreasury);
        Assert.Contains(lookupMethods, m => m.TreasuryId == normalTreasury);

        // قائمة السندات (استبعاد صريح) لا تراها.
        var voucherList = await _db.TreasuryService()
            .ListTreasuriesAsync(actor, branch, excludePayrollOnly: true);
        Assert.DoesNotContain(voucherList, t => t.Id == payrollTreasury);

        // طرق صرف المرتبات تراها كما هي.
        var payrollMethods = await _db.TreasuryRepo.ListBranchMethodsAsync(branch);
        Assert.Contains(payrollMethods, m => m.TreasuryId == payrollTreasury && m.PayrollOnly);
    }
}
