using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من EmployeeAdvanceSettlementTests — تقسيم لسقف 300 سطر (نفس الاختبارات، بلا تغيير).</summary>
public sealed partial class EmployeeAdvanceSettlementTests
{
    /// <summary>
    /// الجزاء: مدين **حساب علاج الموظف** / دائن إيرادات جزاءات الموظفين، وتُسوية عجز الخزينة:
    /// مدين حساب العجز / دائن الخزينة — كلاهما يُرحَّل فورًا — 0232.
    /// </summary>
    [Fact]
    public async Task Penalty_and_treasury_shortage_create_posted_entries()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeePenaltyRevenue,
            chart["4100"].Id);
        // حساب الجزاءات المربوط بالموظفين في إعدادات الحسابات — 0234.
        var penaltiesAccount = chart["5200"].Id;
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeePenalties,
            penaltiesAccount);
        var branch = await _db.CreateBranchAsync("ADS-S9", "فرع الجزاءات والعجز");
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E9", "موظف الجزاء",
            chart["5410"].Id);
        var treasury = await CreateTreasuryAsync(actor.UserId, branch, "ADS-T9", chart["1101"].Id);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var penalty = await repo.CreatePenaltyAsync(new EmployeePenaltyInput
        {
            BranchId = branch, EmployeeId = employeeId, Amount = 50,
            DocDate = DateTime.Today, Notes = "تأخير"
        }, actor.UserId);
        Assert.StartsWith("PEN", penalty.DocNo);
        // حساب الجزاءات المربوط في إعدادات الحسابات (مدين) وإيرادات الجزاءات (دائن) — 0234.
        Assert.Equal(penaltiesAccount, penalty.DebitAccountId);
        Assert.Equal(chart["4100"].Id, penalty.CreditAccountId);

        var shortage = await repo.CreateShortageSettlementAsync(new TreasuryShortageInput
        {
            BranchId = branch, TreasuryId = treasury, EmployeeId = employeeId, Amount = 30,
            DocDate = DateTime.Today, ShortageAccountId = chart["5100"].Id, Notes = "عجز"
        }, actor.UserId);
        Assert.StartsWith("TSH", shortage.DocNo);
        // مدين حساب الجزاءات المربوط بالموظفين / دائن حساب عجز الخزينة — 0234.
        Assert.Equal(penaltiesAccount, shortage.DebitAccountId);
        Assert.Equal(chart["5100"].Id, shortage.CreditAccountId);

        // الجزاء وتسوية العجز يظهران في «التسجيلات المربوطة» على **حساب الجزاءات** باسم الموظف — 0234.
        var filter = new EmployeeAdvanceFilter
        { BranchId = branch, EmployeeId = employeeId };
        var postings = await repo.ListLinkedPostingsAsync(filter);
        Assert.Equal(2, postings.Count);
        Assert.All(postings, p => Assert.Equal(penaltiesAccount, p.AccountId));
        Assert.All(postings, p => Assert.Equal(employeeId, p.EmployeeId));
        Assert.All(postings, p => Assert.Equal(EmployeeAdvancePostingKinds.PenaltyAccount, p.Kind));
        Assert.Equal("موظف الجزاء", postings[0].EmployeeName);
        Assert.Contains(postings, p => p.Debit == 50m);
        Assert.Contains(postings, p => p.Debit == 30m);

        // حساب الجزاءات يظهر تلقائيًا في تبويب «الحسابات المربوطة» — 0234.
        var linkedAccounts = await repo.ListLinkedAccountsAsync();
        Assert.Contains(linkedAccounts, a => a.AccountId == penaltiesAccount && a.IsAutomatic);

        // عجز الخزينة لا يُطالب بمطابقته مع حسابات الموظفين: لا يظهر في التسجيلات المربوطة.
        Assert.DoesNotContain(await repo.ListLinkedPostingsAsync(
                new EmployeeAdvanceFilter { BranchId = branch }),
            p => p.AccountId == chart["1101"].Id);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        foreach (var entryId in new[] { penalty.JournalEntryId, shortage.JournalEntryId })
        {
            Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
                "SELECT status FROM journal_entries WHERE id = @id", new { id = entryId }));
            Assert.Equal(2, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*)::int FROM journal_entry_lines WHERE entry_id = @id",
                new { id = entryId }));
        }
    }
}
