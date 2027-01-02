using Dapper;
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

    [Fact]
    public async Task Payroll_only_treasury_excluded_from_all_shift_surfaces()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("PO-B-2", "فرع شفت مرتبات فقط");

        var payrollTreasury = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(payrollTreasury, new TreasuryInput
        {
            BranchId = branch, Code = "PO-PAY-2", NameAr = "خزينة المرتبات",
            TreasuryType = TreasuryTypes.Bank, AccountId = chart["1101"].Id,
            PayrollOnly = true, FollowInShift = true
        }, actor.UserId);
        var normalTreasury = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(normalTreasury, new TreasuryInput
        {
            BranchId = branch, Code = "PO-CASH-2", NameAr = "نقدي عادي",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);

        // «للمرتبات فقط» تطفي متابعة الشفت خادميًا حتى لو طُلبت مفعّلة.
        var treasuries = await _db.TreasuryRepo.ListTreasuriesAsync(branch);
        Assert.False(treasuries.First(t => t.Id == payrollTreasury).FollowInShift);

        // أرصدة الفتح وفحص النقدية ومطابقة الأستاذ: العادية فقط.
        var opening = await _db.TreasuryRepo.GetShiftOpeningBalancesAsync(branch);
        Assert.DoesNotContain(opening.Treasuries, t => t.TreasuryId == payrollTreasury);
        Assert.Contains(opening.Treasuries, t => t.TreasuryId == normalTreasury);
        var availability = await _db.TreasuryRepo.CashAvailabilityAsync([branch]);
        Assert.DoesNotContain(availability.Single().Treasuries,
            t => t.TreasuryId == payrollTreasury);
        var reconciliation = await _db.TreasuryRepo.ListShiftGlReconciliationAsync(branch);
        Assert.DoesNotContain(reconciliation, r => r.TreasuryId == payrollTreasury);

        var shiftId = Guid.CreateVersion7();
        await _db.TreasuryRepo.OpenShiftAsync(shiftId,
            new ShiftInput { BranchId = branch, NormalShift = true }, actor.UserId);

        // صف عدّ قديم لخزينة صارت للمرتبات فقط (مزروع يدويًا كما قبل الإصلاح):
        // يُتخطى في التقرير والإغلاق والاعتماد ولا يُحذف.
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync("""
                INSERT INTO shift_cash_counts (id, shift_id, treasury_id, opening_cash,
                    expected_cash, counted_cash, variance, status)
                VALUES (@id, @shiftId, @treasuryId, 0, -500, 0, 500, 'open')
                """, new { id = Guid.CreateVersion7(), shiftId, treasuryId = payrollTreasury });

        var report = await _db.TreasuryRepo.GetShiftReportAsync(shiftId);
        Assert.DoesNotContain(report.CashCounts, c => c.TreasuryId == payrollTreasury);
        Assert.Contains(report.CashCounts, c => c.TreasuryId == normalTreasury);

        var closed = await _db.TreasuryRepo.CloseShiftAsync(shiftId,
            [new ShiftCashCountInput { TreasuryId = normalTreasury, CountedCash = 0 },
             new ShiftCashCountInput { TreasuryId = payrollTreasury, CountedCash = 0 }],
            null, actor.UserId, false);
        Assert.Equal(0m, closed.ExpectedCash);
        Assert.Equal(0m, closed.CountedCash);
        Assert.Equal(0m, closed.Variance);

        await _db.TreasuryRepo.ReviewShiftAsync(shiftId, actor.UserId);
        await using (var connection = await _db.Factory.OpenAsync())
        {
            // لا قيد فرق لصف خزينة المرتبات، والصف القديم باقٍ كما هو.
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>("""
                SELECT count(*)::int FROM journal_entries e
                JOIN shift_cash_counts c ON c.id = e.source_id
                WHERE e.source_type = 'cash_shift' AND c.treasury_id = @treasuryId
                """, new { treasuryId = payrollTreasury }));
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*)::int FROM shift_cash_counts WHERE treasury_id = @treasuryId",
                new { treasuryId = payrollTreasury }));
        }
    }
}
