using Dapper;
using Npgsql;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// قيد استحقاق المرتبات المجمّع لكل فرع (0309): قيد واحد لكل فرع داخل الدورة بنفس
/// الحسابات والمبالغ، تاريخ استحقاق = آخر يوم في شهر فترة المرتب (أو تاريخ الشاشة)،
/// رابط لكل (دورة، نوع، فرع)، عكس كل قيود الفروع عند إعادة الفتح، وحماية تكرار لكل فرع.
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
    private async Task<Guid> CreateApprovedRunAsync(Guid? branch, DateOnly salaryFrom,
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

    private async Task<int> AccrualLinkCountAsync(Guid runId, string status)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM payroll_journal_links WHERE payroll_run_id = @runId " +
            "AND posting_type = 'accrual' AND branch_id IS NOT NULL AND status = @status",
            new { runId, status });
    }

    [Fact]
    public async Task Run_spanning_two_branches_posts_one_aggregated_entry_per_branch()
    {
        await SeedPayrollDefaultsAsync();
        var first = await _db.CreateBranchAsync("AC-B-1", "فرع استحقاق أول");
        var second = await _db.CreateBranchAsync("AC-B-2", "فرع استحقاق ثانٍ");
        var a1 = await CreateEmployeeAsync("AC-E-1", first);
        var a2 = await CreateEmployeeAsync("AC-E-2", first);
        var b1 = await CreateEmployeeAsync("AC-E-3", second);
        var runId = await CreateApprovedRunAsync(null, new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 15), (a1, 1000m, 800m), (a2, 2000m, 1600m), (b1, 500m, 500m));
        var actor = await _db.AdminActorAsync();

        var count = await Posting().PostRunAsync(runId, actor.UserId, actor);

        Assert.Equal(2, count);
        var entries = await AccrualEntriesAsync(runId);
        Assert.Equal(2, entries.Count);
        var entryOfFirst = Assert.Single(entries, e => e.BranchId == first);
        var entryOfSecond = Assert.Single(entries, e => e.BranchId == second);
        Assert.Equal(new DateTime(2026, 12, 31), entryOfFirst.EntryDate.Date);
        Assert.Equal(new DateTime(2026, 12, 31), entryOfSecond.EntryDate.Date);
        Assert.Equal(3000m, entryOfFirst.TotalDebit);
        Assert.Equal(3000m, entryOfFirst.TotalCredit);
        Assert.Equal(500m, entryOfSecond.TotalDebit);
        Assert.Equal(500m, entryOfSecond.TotalCredit);
        Assert.All(entries, e => Assert.Equal("posted", e.Status));
        Assert.Equal(2, await AccrualLinkCountAsync(runId, "posted"));

        // الترحيل مرة أخرى لا ينشئ قيداً ثانياً لأي فرع (حماية التكرار لكل فرع).
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(
            "UPDATE payroll_runs SET status = 'approved' WHERE id = @runId", new { runId });
        var again = await Posting().PostRunAsync(runId, actor.UserId, actor);
        Assert.Equal(0, again);
        Assert.Equal(2, (await AccrualEntriesAsync(runId)).Count);
    }

    [Fact]
    public async Task Accrual_date_can_be_overridden_at_posting_time()
    {
        await SeedPayrollDefaultsAsync();
        var branch = await _db.CreateBranchAsync("AC-B-3", "فرع تاريخ الاستحقاق");
        var employee = await CreateEmployeeAsync("AC-E-4", branch);
        var runId = await CreateApprovedRunAsync(branch, new DateOnly(2027, 1, 1),
            new DateOnly(2027, 1, 20), (employee, 900m, 900m));
        var actor = await _db.AdminActorAsync();

        await Posting().PostRunAsync(runId, actor.UserId, actor, new DateOnly(2027, 2, 5));

        var entry = Assert.Single(await AccrualEntriesAsync(runId));
        Assert.Equal(new DateTime(2027, 2, 5), entry.EntryDate.Date);
    }

    [Fact]
    public async Task Reopening_reverses_every_branch_entry_and_allows_fresh_ones()
    {
        await SeedPayrollDefaultsAsync();
        var first = await _db.CreateBranchAsync("AC-B-4", "فرع عكس أول");
        var second = await _db.CreateBranchAsync("AC-B-5", "فرع عكس ثانٍ");
        var a1 = await CreateEmployeeAsync("AC-E-5", first);
        var b1 = await CreateEmployeeAsync("AC-E-6", second);
        var runId = await CreateApprovedRunAsync(null, new DateOnly(2026, 11, 1),
            new DateOnly(2026, 11, 30), (a1, 500m, 500m), (b1, 700m, 700m));
        var actor = await _db.AdminActorAsync();
        await Posting().PostRunAsync(runId, actor.UserId, actor);

        var run = (await new PayrollRunRepository(_db.Factory).GetAsync(runId))!;
        var reversed = await Posting().ReopenPostingAsync(runId, run.Version, actor.UserId);

        Assert.Equal(2, reversed);
        var originals = await AccrualEntriesAsync(runId);
        Assert.Equal(2, originals.Count);
        Assert.All(originals, e => Assert.True(e.IsReversed));
        await using var connection = await _db.Factory.OpenAsync();
        Assert.Equal(2, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM journal_entries WHERE reversal_of_id = ANY(@ids)",
            new { ids = originals.Select(e => e.Id).ToArray() }));
        Assert.Equal(2, await AccrualLinkCountAsync(runId, "reversed"));

        // إعادة الترحيل بعد العكس: قيد جديد واحد لكل فرع (source_id مشتق من المعكوس).
        await connection.ExecuteAsync(
            "UPDATE payroll_runs SET status = 'approved' WHERE id = @runId", new { runId });
        var again = await Posting().PostRunAsync(runId, actor.UserId, actor);
        Assert.Equal(2, again);
        var entries = await AccrualEntriesAsync(runId);
        Assert.Equal(4, entries.Count);
        Assert.Single(entries, e => !e.IsReversed && e.BranchId == first);
        Assert.Single(entries, e => !e.IsReversed && e.BranchId == second);
    }

    [Fact]
    public async Task Closed_period_in_one_branch_rejects_the_whole_run_and_names_the_branch()
    {
        await SeedPayrollDefaultsAsync();
        var open = await _db.CreateBranchAsync("AC-B-6", "فرع مفتوح");
        var closed = await _db.CreateBranchAsync("AC-B-7", "فرع مقفول الفترة");
        var a1 = await CreateEmployeeAsync("AC-E-7", open);
        var b1 = await CreateEmployeeAsync("AC-E-8", closed);
        var runId = await CreateApprovedRunAsync(null, new DateOnly(2026, 10, 1),
            new DateOnly(2026, 10, 20), (a1, 400m, 400m), (b1, 600m, 600m));
        var actor = await _db.AdminActorAsync();

        await using (var connection = await _db.Factory.OpenAsync())
        {
            var periodId = Guid.CreateVersion7();
            await connection.ExecuteAsync("""
                INSERT INTO fiscal_periods (id, code, name_ar, start_date, end_date, status)
                VALUES (@periodId, 'AC-P-0309', 'فترة اختبار 0309', @from, @to, 'OPEN')
                """, new { periodId, from = new DateTime(2026, 10, 1), to = new DateTime(2026, 10, 31) });
            await connection.ExecuteAsync("""
                INSERT INTO period_scope_closures (period_id, scope_type, branch_id,
                    module_code, status)
                VALUES (@periodId, 'BRANCH', @closed, 'ACCOUNTING', 'CLOSED')
                """, new { periodId, closed });
        }

        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            Posting().PostRunAsync(runId, actor.UserId, actor));

        Assert.Equal("validation.payroll_period_closed_branch", error.Code);
        Assert.Equal("فرع مقفول الفترة", error.Args["branch"]);
        Assert.Equal("AC-P-0309", error.Args["period"]);
        Assert.Empty(await AccrualEntriesAsync(runId));
    }
}
