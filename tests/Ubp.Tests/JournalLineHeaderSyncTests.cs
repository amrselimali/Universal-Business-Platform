using System.Reflection;
using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// توحيد فرع القيد وتاريخه (0306): رأس القيد هو المصدر الوحيد، وفرع
/// السطر وتاريخه نسخة مفروضة منه، وحارس الخزينة وشاشة المطابقة
/// يقرآن الرأس بنفس أساس التاريخ فيقفل الرقمان.
/// </summary>
public sealed class JournalLineHeaderSyncTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public JournalLineHeaderSyncTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid OtherBranch, Guid TreasuryId,
        Dictionary<string, Account> Chart);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await TreasuryFixtures.MapDefaultsAsync(_db, actor, chart);
        var branch = await _db.CreateBranchAsync("SYNC-B-" + suffix, "فرع مزامنة " + suffix);
        var other = await _db.CreateBranchAsync("SYNC-O-" + suffix, "فرع آخر " + suffix);
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "SYNC-T-" + suffix, NameAr = "خزينة مزامنة " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            FollowInShift = true
        }, actor.UserId);
        return new Fixture(branch, other, treasuryId, chart);
    }

    /// <summary>متاح الحارس بلا شفت مفتوح (دالة داخلية تُستدعى بالانعكاس).</summary>
    private async Task<decimal> GuardAvailableAsync(Guid treasuryId, Guid branchId)
    {
        var method = typeof(OperatingExpenseRepository).GetMethod(
            "TreasuryAvailableBalanceAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await using var connection = await _db.Factory.OpenAsync();
        var task = (Task<decimal>)method.Invoke(null,
            new object?[] { connection, null, treasuryId, branchId, null,
                CancellationToken.None })!;
        return await task;
    }

    [Fact]
    public async Task Line_written_with_wrong_branch_and_date_takes_header_values()
    {
        var f = await SetupAsync("1");
        var entry = await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today.AddDays(-3),
            f.Chart["1101"].Id, f.Chart["4100"].Id, 700);

        await using var connection = await _db.Factory.OpenAsync();
        var lines = (await connection.QueryAsync<(Guid BranchId, DateTime EntryDate)>(
            "SELECT branch_id AS BranchId, entry_date::timestamp AS EntryDate " +
            "FROM journal_entry_lines WHERE entry_id = @id", new { id = entry.Id })).ToList();
        Assert.All(lines, l =>
        {
            Assert.Equal(f.Branch, l.BranchId);
            Assert.Equal(DateTime.Today.AddDays(-3), l.EntryDate.Date);
        });

        // كتابة سطر جديد على مسودة بفرع وتاريخ مخالفين تُصحَّح من الرأس.
        var draft = await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today.AddDays(-2),
            f.Chart["1101"].Id, f.Chart["4100"].Id, 10);
        await connection.ExecuteAsync("""
            ALTER TABLE journal_entries DISABLE TRIGGER trg_journal_entry_guard;
            UPDATE journal_entries SET status = 'draft' WHERE id = @id;
            ALTER TABLE journal_entries ENABLE TRIGGER trg_journal_entry_guard;
            """, new { id = draft.Id });
        await connection.ExecuteAsync("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, debit, credit, branch_id, entry_date)
            VALUES (gen_random_uuid(), @id, 99, @account, 5, 0, @other, @wrongDate)
            """, new
        {
            id = draft.Id, account = f.Chart["1101"].Id, other = f.OtherBranch,
            wrongDate = DateTime.Today.AddDays(30)
        });
        var line = await connection.QuerySingleAsync<(Guid BranchId, DateTime EntryDate)>(
            "SELECT branch_id AS BranchId, entry_date::timestamp AS EntryDate " +
            "FROM journal_entry_lines WHERE entry_id = @id AND line_no = 99",
            new { id = draft.Id });
        Assert.Equal(f.Branch, line.BranchId);
        Assert.Equal(DateTime.Today.AddDays(-2), line.EntryDate.Date);
    }

    [Fact]
    public async Task Draft_header_branch_and_date_change_flows_to_lines()
    {
        var f = await SetupAsync("2");
        var entry = await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today.AddDays(-4),
            f.Chart["1101"].Id, f.Chart["4100"].Id, 300);

        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            ALTER TABLE journal_entries DISABLE TRIGGER trg_journal_entry_guard;
            UPDATE journal_entries SET status = 'draft' WHERE id = @id;
            ALTER TABLE journal_entries ENABLE TRIGGER trg_journal_entry_guard;
            UPDATE journal_entries SET branch_id = @other, entry_date = @date WHERE id = @id;
            """, new { id = entry.Id, other = f.OtherBranch, date = DateTime.Today.AddDays(-1) });

        var lines = (await connection.QueryAsync<(Guid BranchId, DateTime EntryDate)>(
            "SELECT branch_id AS BranchId, entry_date::timestamp AS EntryDate " +
            "FROM journal_entry_lines WHERE entry_id = @id", new { id = entry.Id })).ToList();
        Assert.All(lines, l =>
        {
            Assert.Equal(f.OtherBranch, l.BranchId);
            Assert.Equal(DateTime.Today.AddDays(-1), l.EntryDate.Date);
        });
    }

    [Fact]
    public async Task Reconciliation_and_guard_read_header_branch_and_entry_date()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("3");
        var entry = await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today.AddDays(-5),
            f.Chart["1101"].Id, f.Chart["4100"].Id, 1000);
        // قيد مرحّل بتاريخ مستقبلي: لا يدخل متاح اليوم ولا أستاذ اليوم.
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today.AddDays(7),
            f.Chart["1101"].Id, f.Chart["4100"].Id, 400);

        // اختلاف قديم مصطنع في نسخة السطر: القراءتان على الرأس فلا يتأثران.
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            ALTER TABLE journal_entry_lines DISABLE TRIGGER trg_journal_line_guard;
            ALTER TABLE journal_entry_lines DISABLE TRIGGER trg_journal_line_sync_header;
            UPDATE journal_entry_lines SET branch_id = @other,
                   entry_date = entry_date + 60 WHERE entry_id = @id;
            ALTER TABLE journal_entry_lines ENABLE TRIGGER trg_journal_line_sync_header;
            ALTER TABLE journal_entry_lines ENABLE TRIGGER trg_journal_line_guard;
            """, new { id = entry.Id, other = f.OtherBranch });

        var row = (await _db.TreasuryService()
                .ListShiftGlReconciliationAsync(actor, f.Branch,
                DateTime.Today.AddDays(-30), DateTime.Today))
            .Single(r => r.TreasuryId == f.TreasuryId);
        Assert.Equal(1000m, row.GlBalance);
        Assert.Equal(1000m, await GuardAvailableAsync(f.TreasuryId, f.Branch));
        Assert.Equal(0m, await GuardAvailableAsync(f.TreasuryId, f.OtherBranch));
    }

    [Fact]
    public async Task Entry_created_in_shift_but_dated_before_period_lands_in_opening_gap()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("4");
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today.AddDays(-10),
            f.Chart["1101"].Id, f.Chart["4100"].Id, 100000);
        var shiftId = (await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput
        { NormalShift = true, BranchId = f.Branch })).Id;

        // أُنشئ الآن داخل نافذة الشفت لكن تاريخه أمس: أول مدة لا حركة فترة.
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today.AddDays(-1),
            f.Chart["1101"].Id, f.Chart["4100"].Id, 500);

        var detail = await _db.TreasuryService()
            .GetShiftGlReconciliationDetailAsync(actor, f.TreasuryId, f.Branch);
        Assert.Equal(-500m, detail.OpeningGap);
        Assert.Equal(0m, detail.PostedInShift);
        Assert.Equal(0m, detail.PostedAfterShift);
        Assert.Equal(0m, detail.Unexplained);
        _ = shiftId;
    }
}
