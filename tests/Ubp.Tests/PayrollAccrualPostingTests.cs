using Dapper;
using Npgsql;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// قيد استحقاق المرتبات المجمّع (0309): قيد واحد لكل دورة بنفس الحسابات والمبالغ،
/// تاريخ استحقاق = آخر يوم في شهر فترة المرتب (أو تاريخ الشاشة)، رابط واحد للدورة،
/// وعكس واحد عند إعادة الفتح مع بقاء حماية التكرار.
/// </summary>
public sealed class PayrollAccrualPostingTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public PayrollAccrualPostingTests(TestDb db) => _db = db;

    private PayrollPostingService Posting() =>
        new(new PayrollRunRepository(_db.Factory), _db.EmployeeRepo,
            new JournalRepository(_db.Factory), new JournalEntryRepository(_db.Factory),
            new JournalPostingRepository(_db.Factory), new AccountingSettingsRepository(_db.Factory),
            new EmployeeAdvanceRepository(_db.Factory), _db.Permissions(),
            new PayrollAuditWriter(new AuditService(_db.AuditRepo)), _db.Factory);

    private async Task<Guid> CreateEmployeeAsync(string code, Guid branch)
    {
        var actor = await _db.AdminActorAsync();
        var id = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
        { Code = code, NameAr = code, BranchId = branch }, actor.UserId);
        return id;
    }

    /// <summary>دورة معتمدة بموظفين ونتائجهم (بلا تفاصيل: بلا ضريبة ولا خصومات أخرى).</summary>
    private async Task<Guid> CreateApprovedRunAsync(Guid branch, DateOnly salaryFrom,
        DateOnly salaryTo, params (Guid EmployeeId, decimal Gross, decimal Net)[] results)
    {
        var runId = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to, expected_payment_date)
            VALUES (@runId, 'approved', @branch, @salaryFrom, @salaryTo, @salaryFrom, @salaryTo,
                    @salaryTo)
            """, new { runId, branch, salaryFrom, salaryTo });
        foreach (var (employeeId, gross, net) in results)
            await connection.ExecuteAsync("""
                INSERT INTO payroll_results (id, payroll_run_id, employee_id, currency_code,
                    gross_amount, deductions_amount, net_amount, calculation_version)
                VALUES (@id, @runId, @employeeId, 'EGP', @gross, @gross - @net, @net, 'v1')
                """, new { id = Guid.CreateVersion7(), runId, employeeId, gross, net });
        return runId;
    }

    /// <summary>حسابات الترحيل الافتراضية المطلوبة (مصروف/صافي/ضريبة/خصومات/تأمينات).</summary>
    /// <summary>
    /// حسابات الترحيل الافتراضية المطلوبة — تُختار بالنوع (مصروف + التزامات عادية)،
    /// لا بحسابات ذمم/موردين التي يشترط الحارس لها طرفاً (PARTY_REQUIRED).
    /// </summary>
    private async Task SeedPayrollDefaultsAsync()
    {
        await _db.SeedAccountingAsync();
        await using var connection = await _db.Factory.OpenAsync();
        var accounts = (await connection.QueryAsync<(Guid Id, string Type)>(new CommandDefinition(
            "SELECT id, account_type FROM accounts WHERE NOT is_group AND is_active " +
            "ORDER BY code"))).ToList();
        var expense = accounts.First(a => a.Type == "expense").Id;
        var liabilities = accounts.Where(a => a.Type == "liability_current").Select(a => a.Id).ToList();
        Guid Liability(int index) => liabilities[index % liabilities.Count];
        var map = new Dictionary<string, Guid>
        {
            ["payroll_salary_expense"] = expense,
            ["payroll_payable"] = Liability(0),
            ["payroll_tax_payable"] = Liability(1),
            ["payroll_deductions_payable"] = Liability(2),
            ["payroll_employer_payable"] = Liability(3)
        };
        foreach (var (key, account) in map)
            await connection.ExecuteAsync("""
                INSERT INTO posting_defaults (setting_key, account_id)
                VALUES (@key, @account)
                ON CONFLICT (setting_key) DO UPDATE SET account_id = EXCLUDED.account_id
                """, new { key, account });
    }

    private sealed class AccrualEntry
    {
        public Guid Id { get; set; }
        public DateTime EntryDate { get; set; }
        public Guid BranchId { get; set; }
        public string Status { get; set; } = "";
        public bool IsReversed { get; set; }
        public decimal TotalDebit { get; set; }
        public decimal TotalCredit { get; set; }
    }

    private async Task<List<AccrualEntry>> AccrualEntriesAsync(Guid runId)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return (await connection.QueryAsync<AccrualEntry>(new CommandDefinition("""
            SELECT id AS Id, entry_date AS EntryDate, branch_id AS BranchId, status AS Status,
                   is_reversed AS IsReversed, total_debit AS TotalDebit, total_credit AS TotalCredit
            FROM journal_entries
            WHERE source_type = 'payroll' AND description LIKE 'Payroll accrual%'
              AND reference = @reference
            ORDER BY created_at
            """, new { reference = $"PAYROLL-{runId:N}" }))).ToList();
    }

    [Fact]
    public async Task Approved_run_posts_one_aggregated_accrual_entry_on_month_end()
    {
        await SeedPayrollDefaultsAsync();
        var branch = await _db.CreateBranchAsync("AC-B-1", "فرع استحقاق مجمّع");
        var first = await CreateEmployeeAsync("AC-E-1", branch);
        var second = await CreateEmployeeAsync("AC-E-2", branch);
        var runId = await CreateApprovedRunAsync(branch, new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 15), (first, 1000m, 800m), (second, 2000m, 1600m));

        var count = await Posting().PostRunAsync(runId, (await _db.AdminActorAsync()).UserId,
            await _db.AdminActorAsync());

        Assert.Equal(1, count);
        var entry = Assert.Single(await AccrualEntriesAsync(runId));
        Assert.Equal("posted", entry.Status);
        Assert.Equal(new DateTime(2026, 12, 31), entry.EntryDate.Date);
        Assert.Equal(branch, entry.BranchId);
        Assert.Equal(3000m, entry.TotalDebit);
        Assert.Equal(3000m, entry.TotalCredit);

        await using var connection = await _db.Factory.OpenAsync();
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM payroll_journal_links WHERE payroll_run_id = @runId " +
            "AND posting_type = 'accrual' AND status = 'posted'", new { runId }));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM payroll_journal_links WHERE payroll_run_id = @runId " +
            "AND posting_type LIKE 'accrual:%'", new { runId }));

        // الترحيل مرة أخرى لا ينشئ قيداً ثانياً (حماية التكرار).
        await connection.ExecuteAsync(
            "UPDATE payroll_runs SET status = 'approved' WHERE id = @runId", new { runId });
        var again = await Posting().PostRunAsync(runId, (await _db.AdminActorAsync()).UserId,
            await _db.AdminActorAsync());
        Assert.Equal(0, again);
        Assert.Single(await AccrualEntriesAsync(runId));
    }

    [Fact]
    public async Task Accrual_date_can_be_overridden_at_posting_time()
    {
        await SeedPayrollDefaultsAsync();
        var branch = await _db.CreateBranchAsync("AC-B-2", "فرع تاريخ الاستحقاق");
        var employee = await CreateEmployeeAsync("AC-E-3", branch);
        var runId = await CreateApprovedRunAsync(branch, new DateOnly(2027, 1, 1),
            new DateOnly(2027, 1, 20), (employee, 900m, 900m));

        await Posting().PostRunAsync(runId, (await _db.AdminActorAsync()).UserId,
            await _db.AdminActorAsync(), new DateOnly(2027, 2, 5));

        var entry = Assert.Single(await AccrualEntriesAsync(runId));
        Assert.Equal(new DateTime(2027, 2, 5), entry.EntryDate.Date);
    }

    [Fact]
    public async Task Reopening_reverses_the_single_entry_and_allows_a_fresh_one()
    {
        await SeedPayrollDefaultsAsync();
        var branch = await _db.CreateBranchAsync("AC-B-3", "فرع عكس الاستحقاق");
        var first = await CreateEmployeeAsync("AC-E-4", branch);
        var second = await CreateEmployeeAsync("AC-E-5", branch);
        var runId = await CreateApprovedRunAsync(branch, new DateOnly(2026, 11, 1),
            new DateOnly(2026, 11, 30), (first, 500m, 500m), (second, 700m, 700m));
        var actor = await _db.AdminActorAsync();
        await Posting().PostRunAsync(runId, actor.UserId, actor);

        var run = (await new PayrollRunRepository(_db.Factory).GetAsync(runId))!;
        var reversed = await Posting().ReopenPostingAsync(runId, run.Version, actor.UserId);

        Assert.Equal(1, reversed);
        var entry = Assert.Single(await AccrualEntriesAsync(runId));
        Assert.True(entry.IsReversed);
        await using var connection = await _db.Factory.OpenAsync();
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM journal_entries WHERE reversal_of_id = @entryId",
            new { entryId = entry.Id }));
        Assert.Equal("reversed", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM payroll_journal_links WHERE payroll_run_id = @runId " +
            "AND posting_type = 'accrual'", new { runId }));

        // إعادة الترحيل بعد العكس: قيد جديد واحد فقط (source_id مشتق من المعكوس).
        await connection.ExecuteAsync(
            "UPDATE payroll_runs SET status = 'approved' WHERE id = @runId", new { runId });
        var again = await Posting().PostRunAsync(runId, actor.UserId, actor);
        Assert.Equal(1, again);
        var entries = await AccrualEntriesAsync(runId);
        Assert.Equal(2, entries.Count);
        Assert.Single(entries, e => !e.IsReversed);
    }
}
