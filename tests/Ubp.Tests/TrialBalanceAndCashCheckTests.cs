using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// ميزان المراجعة بحدود اليوم كما في قيود اليومية، وفحص مطابقة
/// الأرصدة الشهرية المجمّعة، وفحص النقدية المتاحة لكل فرع منفصلاً
/// بنفس معادلة حارس الخزينة وبصلاحية منفصلة.
/// </summary>
public sealed class TrialBalanceAndCashCheckTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public TrialBalanceAndCashCheckTests(TestDb db) => _db = db;

    [Fact]
    public async Task Trial_balance_period_is_exact_by_day_not_by_month()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("TB-B1", "فرع الميزان");
        var cash = chart["1101"].Id;
        var revenue = chart["4100"].Id;

        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 10, 15), cash, revenue, 1000);
        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 11, 10), cash, revenue, 200);
        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 11, 24), cash, revenue, 300);
        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 11, 25), cash, revenue, 400);

        var reports = _db.AccountingReports();

        // إلى 24 نوفمبر: لا يدخل قيد 25 نوفمبر، وقيد 10 نوفمبر افتتاحي.
        var day = await reports.TrialBalanceForBranchesAsync(actor,
            new DateTime(2026, 11, 24), new DateTime(2026, 11, 24), new[] { branch });
        var row = day.Rows.Single(r => r.Code == "1101");
        Assert.Equal(1200m, row.OpeningDebit);
        Assert.Equal(300m, row.Debit);
        Assert.False(day.HasGlMismatch);

        // من أول نوفمبر إلى 24: حركة الشهر الجزئي من السطور، والافتتاحي أكتوبر.
        var monthToDay = await reports.TrialBalanceForBranchesAsync(actor,
            new DateTime(2026, 11, 1), new DateTime(2026, 11, 24), new[] { branch });
        row = monthToDay.Rows.Single(r => r.Code == "1101");
        Assert.Equal(1000m, row.OpeningDebit);
        Assert.Equal(500m, row.Debit);

        // شهر كامل: من الأرصدة المجمّعة، وبنفس النتيجة.
        var fullMonth = await reports.TrialBalanceForBranchesAsync(actor,
            new DateTime(2026, 11, 1), new DateTime(2026, 11, 30), new[] { branch });
        row = fullMonth.Rows.Single(r => r.Code == "1101");
        Assert.Equal(1000m, row.OpeningDebit);
        Assert.Equal(900m, row.Debit);
        Assert.True(fullMonth.IsBalanced);
    }

    [Fact]
    public async Task Trial_balance_warns_when_aggregated_balances_differ_from_journal()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("TB-B2", "فرع المطابقة");
        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 11, 24),
            chart["1101"].Id, chart["4100"].Id, 300);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        try
        {
            // انحراف مقصود في المجمّعات كما لو كُتبت خارج الترحيل الطبيعي.
            await connection.ExecuteAsync("""
                UPDATE gl_balances SET debit = debit + 50
                WHERE branch_id = @branch AND account_id = @account
                  AND period_month = date '2026-11-01'
                """, new { branch, account = chart["1101"].Id });

            var report = await _db.AccountingReports().TrialBalanceForBranchesAsync(actor,
                new DateTime(2026, 11, 1), new DateTime(2026, 11, 30), new[] { branch });

            Assert.True(report.HasGlMismatch);
            var mismatch = Assert.Single(report.GlMismatches);
            Assert.Equal(branch, mismatch.BranchId);
            Assert.Equal("1101", mismatch.AccountCode);
            Assert.Equal(350m, mismatch.AggregatedDebit);
            Assert.Equal(300m, mismatch.JournalDebit);
            Assert.Equal(50m, mismatch.DebitDifference);
        }
        finally
        {
            await connection.ExecuteAsync("""
                UPDATE gl_balances SET debit = debit - 50
                WHERE branch_id = @branch AND account_id = @account
                  AND period_month = date '2026-11-01'
                """, new { branch, account = chart["1101"].Id });
        }
    }

    [Fact]
    public async Task Cash_check_is_per_branch_and_lines_sum_to_guard_available()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var first = await _db.CreateBranchAsync("TB-C1", "فرع نقدية أول");
        var second = await _db.CreateBranchAsync("TB-C2", "فرع نقدية ثانٍ");

        // خزينة مشتركة واحدة: الرقم لكل فرع وحده لا مجمعاً.
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = first, IsCompanyWide = true, Code = "TB-T1",
            NameAr = "خزينة مشتركة للفحص", TreasuryType = TreasuryTypes.Cash,
            AccountId = chart["1101"].Id
        }, actor.UserId);

        await _db.PostBalancedEntryAsync(first, DateTime.Today,
            chart["1101"].Id, chart["4100"].Id, 1000);
        await _db.PostBalancedEntryAsync(second, DateTime.Today,
            chart["1101"].Id, chart["4100"].Id, 500);
        // قيد مسودة على حساب الخزينة في الفرع الأول يحجز 200 بإشارته.
        await _db.JournalEntryService().CreateAsync(actor, new JournalEntryInput
        {
            JournalId = await _db.JournalIdByCodeAsync("GEN"),
            BranchId = first, EntryDate = DateTime.Today,
            Description = "مسودة حاجزة للفحص",
            Lines =
            {
                new JournalEntryLineInput { AccountId = chart["5300"].Id, Debit = 200 },
                new JournalEntryLineInput { AccountId = chart["1101"].Id, Credit = 200 }
            }
        });

        var branches = await _db.TreasuryService().CheckCashAvailabilityAsync(actor);
        var firstCheck = branches.Single(b => b.BranchId == first)
            .Treasuries.Single(t => t.TreasuryId == treasuryId);
        var secondCheck = branches.Single(b => b.BranchId == second)
            .Treasuries.Single(t => t.TreasuryId == treasuryId);

        Assert.False(firstCheck.HasOpenShift);
        Assert.Equal(1000m, firstCheck.Opening);
        Assert.Equal(800m, firstCheck.Available);
        Assert.Equal(firstCheck.Available, firstCheck.Lines.Sum(l => l.Amount));
        Assert.Equal(500m, secondCheck.Opening);
        Assert.Equal(500m, secondCheck.Available);
        Assert.Equal(secondCheck.Available, secondCheck.Lines.Sum(l => l.Amount));
    }

    [Fact]
    public async Task Cash_check_inside_open_shift_details_opening_and_movements()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("TB-C3", "فرع شفت مفتوح");
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "TB-T3", NameAr = "خزينة شفت مفتوح",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today,
            chart["1101"].Id, chart["4100"].Id, 1000);
        await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        // قيد يدوي وارد أثناء الشفت يظهر في الحركات المفصلة.
        await _db.PostBalancedEntryAsync(branch, DateTime.Today,
            chart["1101"].Id, chart["4100"].Id, 250);

        var branches = await _db.TreasuryService().CheckCashAvailabilityAsync(actor);
        var check = branches.Single(b => b.BranchId == branch)
            .Treasuries.Single(t => t.TreasuryId == treasuryId);

        Assert.True(check.HasOpenShift);
        Assert.Equal(1000m, check.Opening);
        Assert.Equal(250m, check.Lines.Single(
            l => l.LabelKey == "treasury.cash_check.journal_movement").Amount);
        Assert.Equal(1250m, check.Available);
        Assert.Equal(check.Available, check.Lines.Sum(l => l.Amount));
    }

    [Fact]
    public async Task Cash_check_requires_its_own_permission()
    {
        var nobody = new ActorContext
        {
            UserId = Guid.CreateVersion7(), Username = "nobody", Name = "بلا صلاحية",
            IsAdmin = false, IsSuperAdmin = false, Language = "ar",
            AllowedBranchIds = Array.Empty<Guid>(), TraceId = "test-trace"
        };
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.TreasuryService().CheckCashAvailabilityAsync(nobody));

        // الصلاحية مسجلة على شاشة الشفتات وحدها.
        var shifts = AppRegistry.ByCode[ScreenCodes.TreasuryShifts];
        Assert.Contains(shifts.Actions,
            a => a.Code == ActionCodes.CheckCashAvailability);
    }
}
