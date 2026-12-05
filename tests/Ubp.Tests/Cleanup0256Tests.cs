using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Migrations;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// هارنس بنود النظافة 0256 (مكررة + فيو + تدقيق + حذف السلفة من مراجعة الشفت).
/// الفيكستشر يبني قاعدة نظيفة بمرحلتين بدل TestDb: المرحلة 1 تطبّق الميجريشنات
/// حتى تقف عند 0239 — المتطلب المسبق الموثق في رسالة 0239 نفسها (ضبط حساب
/// payroll_payable قبل بذر بند LOAN_DEDUCTION) — ثم يُزرع الحد الأدنى
/// (حساب + الافتراضي) وتُستأنف المرحلة 2 حتى 0256، ثم بذر المدير.
/// هذا القيد مسبق ومستقل عن بنود النظافة (0239/0240 من الإصلاح 1).
/// </summary>
public sealed class Cleanup0256Tests : IClassFixture<Cleanup0256Fixture>
{
    private readonly Cleanup0256Fixture _db;
    public Cleanup0256Tests(Cleanup0256Fixture db) => _db = db;

    [Fact]
    public void Migrations_apply_clean_two_phase()
    {
        Assert.Contains("0239", _db.Phase1Error ?? "", StringComparison.Ordinal);
        Assert.True(_db.Phase2Success, "phase2 failed: " + _db.Phase2Error);
        Assert.Contains(_db.AppliedScripts, s => s.Contains("0256", StringComparison.Ordinal));
        Assert.True(_db.AppliedScripts.Count > 240, $"applied={_db.AppliedScripts.Count}");
    }

    [Fact]
    public async Task Views_exist_and_return_rows()
    {
        var branch = await _db.CreateBranchAsync("V26-B1", "فرع الفيو");
        var employeeId = await _db.CreateEmployeeAsync("V26-E1", "موظف الفيو", branch);
        await using var c = await _db.Factory.OpenAsync();
        await c.ExecuteAsync(
            "INSERT INTO payroll_employee_profiles (employee_id, status) VALUES (@id, 'approved')",
            new { id = employeeId });
        await c.ExecuteAsync(
            "INSERT INTO employee_contracts (employee_id, effective_from, currency_code, gross_salary, insurable_salary) " +
            "VALUES (@id, '2026-01-01', 'EGP', 10000, 8000)", new { id = employeeId });
        var centerId = Guid.CreateVersion7();
        await c.ExecuteAsync(
            "INSERT INTO cost_centers (id, code, name_ar, path) VALUES (@id, 'V26-CC1', 'مركز الفيو', '/V26-CC1/')",
            new { id = centerId });
        await c.ExecuteAsync(
            "INSERT INTO employee_cost_centers (employee_id, cost_center_id, allocation_percent, effective_from) " +
            "VALUES (@e, @c, 100, '2026-01-01')", new { e = employeeId, c = centerId });

        var row = await c.QuerySingleAsync<(decimal Gross, decimal Insurable, decimal Loans)>(
            "SELECT gross_salary AS Gross, insurable_salary AS Insurable, outstanding_loans AS Loans " +
            "FROM payroll_employee_full_summary WHERE employee_id = @id", new { id = employeeId });
        Assert.Equal(10000m, row.Gross);
        Assert.Equal(8000m, row.Insurable);
        Assert.Equal(0m, row.Loans);

        var dept = await c.QuerySingleAsync<(int Count, decimal Total)>(
            "SELECT employee_count AS Count, total_gross_salary AS Total " +
            "FROM payroll_department_summary WHERE cost_center_name = 'مركز الفيو'");
        Assert.Equal(1, dept.Count);
        Assert.Equal(10000m, dept.Total);

        Assert.False(await c.ExecuteScalarAsync<bool>(
            "SELECT to_regclass('public.payroll_company_overview') IS NOT NULL"));
    }

    [Fact]
    public async Task Orphan_columns_removed_and_repo_inserts_work()
    {
        await using var c = await _db.Factory.OpenAsync();
        Assert.False(await HasColumnAsync(c, "payroll_journal_links", "posting_batch_id"));
        Assert.False(await HasColumnAsync(c, "payroll_payments", "run_id"));
        Assert.False(await HasColumnAsync(c, "payroll_payments", "payment_status"));
        Assert.True(await HasColumnAsync(c, "payroll_source_allocations", "source_snapshot_id"));
        Assert.False(await HasColumnAsync(c, "payroll_source_allocations", "snapshot_id"));
        var delType = await c.ExecuteScalarAsync<string?>(
            "SELECT confdeltype::text FROM pg_constraint c JOIN pg_class t ON t.oid = c.conrelid " +
            "WHERE t.relname = 'payroll_overrides' AND c.conname = 'payroll_overrides_employee_id_fkey'");
        Assert.Equal("r", delType);

        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("V26-B2", "فرع الربط");
        var employeeId = await _db.CreateEmployeeAsync("V26-E2", "موظف الربط", branch);
        var entry = await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 6, 1),
            chart["1101"].Id, chart["4100"].Id, 100);
        var runId = Guid.CreateVersion7();
        await c.ExecuteAsync(
            "INSERT INTO payroll_runs (id, status, salary_from, salary_to, variables_from, variables_to) " +
            "VALUES (@id, 'draft', '2026-06-01', '2026-06-30', '2026-06-01', '2026-06-30')",
            new { id = runId });

        var runs = new PayrollRunRepository(_db.Factory);
        await runs.SaveJournalLinkAsync(runId, employeeId, entry.Id, "accrual");
        var link = await runs.GetJournalLinkAsync(runId, employeeId);
        Assert.NotNull(link);
        Assert.Equal(entry.Id, link!.JournalEntryId);

        var paymentId = await runs.AddPaymentAsync(new PayrollPayment
        {
            Id = Guid.CreateVersion7(), PayrollRunId = runId, EmployeeId = employeeId,
            PaymentMethodCode = "CASH", Amount = 5000, CurrencyCode = "EGP",
            Status = "pending", IdempotencyKey = "v26-pay-1"
        });
        Assert.Contains(await runs.ListPaymentsAsync(runId), p => p.Id == paymentId);
    }

    [Fact]
    public async Task Audit_filter_includes_advances_and_penalties()
    {
        await using var c = await _db.Factory.OpenAsync();
        var tables = new[]
        {
            "employee_advances", "employee_advance_installments", "employee_advance_settlements",
            "employee_advance_linked_accounts", "employee_penalties", "employee_penalty_installments",
            "payroll_runs", "journal_entries", "employees"
        };
        foreach (var t in tables)
            await c.ExecuteAsync(
                "INSERT INTO audit_log (table_name, record_id, action, new_data) " +
                "VALUES (@t, @r, 'INSERT', '{}'::jsonb)",
                new { t, r = "v26-" + t });
        var rows = await new PayrollReportingRepository(_db.Factory).AuditAsync(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1), 500);
        var seen = rows.Where(r => r.RecordId.StartsWith("v26-", StringComparison.Ordinal))
            .Select(r => r.TableName).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("employee_advances", seen);
        Assert.Contains("employee_advance_installments", seen);
        Assert.Contains("employee_advance_settlements", seen);
        Assert.Contains("employee_advance_linked_accounts", seen);
        Assert.Contains("employee_penalties", seen);
        Assert.Contains("employee_penalty_installments", seen);
        Assert.Contains("payroll_runs", seen);
        Assert.DoesNotContain("journal_entries", seen);
        Assert.DoesNotContain("employees", seen);
    }

    [Fact]
    public async Task Penalty_audit_written_by_service_and_visible()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeePenaltyRevenue,
            chart["4100"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeePenalties,
            chart["5200"].Id);
        var branch = await _db.CreateBranchAsync("V26-B3", "فرع الجزاء");
        var employeeId = await _db.CreateEmployeeAsync("V26-E3", "موظف الجزاء", branch);
        var treasury = await _db.CreateTreasuryAsync(actor.UserId, branch, "V26-T3", chart["1101"].Id);
        var service = _db.AdvanceService();

        var penalty = await service.CreatePenaltyAsync(actor, new EmployeePenaltyInput
        {
            BranchId = branch, EmployeeId = employeeId, Amount = 50,
            DocDate = DateTime.Today, Notes = "تأخير"
        });
        Assert.NotNull(penalty.PenaltyId);

        var shortage = await service.CreateShortageSettlementAsync(actor, new TreasuryShortageInput
        {
            BranchId = branch, TreasuryId = treasury, EmployeeId = employeeId, Amount = 30,
            DocDate = DateTime.Today, ShortageAccountId = chart["5100"].Id, Notes = "عجز"
        });
        Assert.NotNull(shortage.PenaltyId);

        await using var c = await _db.Factory.OpenAsync();
        foreach (var id in new[] { penalty.PenaltyId!.Value, shortage.PenaltyId!.Value })
            Assert.Equal(1, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*)::int FROM audit_log WHERE table_name = 'employee_penalties' " +
                "AND record_id = @id AND action = 'INSERT'", new { id = id.ToString() }));

        var rows = await new PayrollReportingRepository(_db.Factory).AuditAsync(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1), 500);
        Assert.Contains(rows, r => r.TableName == "employee_penalties"
            && r.RecordId == penalty.PenaltyId!.Value.ToString());
        Assert.Contains(rows, r => r.TableName == "employee_penalties"
            && r.RecordId == shortage.PenaltyId!.Value.ToString());
    }

    [Fact]
    public async Task Cancel_posted_advance_keeps_row_reverses_entry_and_excludes_deduction()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("V26-B4", "فرع الإلغاء");
        var treasury = await _db.CreateTreasuryAsync(actor.UserId, branch, "V26-T4", chart["1101"].Id);
        var employeeId = await _db.CreateEmployeeAsync("V26-E4", "موظف الإلغاء", branch);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var advance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury,
            ChargeAccountId = chart["5300"].Id, Amount = 300,
            DocDate = new DateTime(2026, 5, 1)
        }, actor.UserId);
        Assert.Equal("posted", advance.Status);
        Assert.NotNull(advance.JournalEntryId);

        var plan = await repo.CreatePlanAsync(new EmployeeAdvancePlanInput
        {
            AdvanceId = advance.Id, Count = 3, FirstDueDate = new DateTime(2026, 6, 1)
        }, actor.UserId);
        Assert.Equal(3, plan.Count);

        // استهلاك من دورة محسوبة (ليست مرّحلة) — الإلغاء مسموح، وإعادة حساب
        // الدورة نفسها يجب ألا تعيد الخصم بعد الإلغاء.
        var runId = Guid.CreateVersion7();
        await using (var c = await _db.Factory.OpenAsync())
        {
            await c.ExecuteAsync(
                "INSERT INTO payroll_runs (id, status, salary_from, salary_to, variables_from, variables_to) " +
                "VALUES (@id, 'calculated', '2026-06-01', '2026-06-30', '2026-06-01', '2026-06-30')",
                new { id = runId });
            await c.ExecuteAsync(
                "INSERT INTO employee_advance_settlements (id, doc_no, branch_id, employee_id, advance_id, " +
                "installment_id, settle_date, amount, method, offset_account_id, credit_account_id, " +
                "payroll_run_id, origin) VALUES (@id, 'V26-ADS-1', @branch, @emp, @adv, @inst, " +
                "'2026-06-01', 100, 'payroll', @acc, @acc, @run, 'engine')",
                new
                {
                    id = Guid.CreateVersion7(), branch, emp = employeeId, adv = advance.Id,
                    inst = plan[0].Id, acc = chart["2210"].Id, run = runId
                });
        }

        var shiftId = await _db.OpenShiftAsync(branch, treasury, actor.UserId);
        var result = await _db.ShiftEditRepo.DeleteLineAsync(new ShiftLineDeleteInput
        {
            ShiftId = shiftId, EntityType = "employee_advance", DocId = advance.Id
        }, actor.UserId);
        Assert.True(result.Deleted);
        Assert.False(result.DocumentDeleted);

        await using var c2 = await _db.Factory.OpenAsync();
        Assert.Equal("cancelled", await c2.ExecuteScalarAsync<string>(
            "SELECT status FROM employee_advances WHERE id = @id", new { id = advance.Id }));
        Assert.Equal(3, await c2.ExecuteScalarAsync<int>(
            "SELECT COUNT(*)::int FROM employee_advance_installments WHERE advance_id = @id",
            new { id = advance.Id }));
        Assert.Equal(1, await c2.ExecuteScalarAsync<int>(
            "SELECT COUNT(*)::int FROM employee_advance_settlements WHERE advance_id = @id",
            new { id = advance.Id }));
        Assert.Equal("posted", await c2.ExecuteScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = advance.JournalEntryId!.Value }));
        var reversal = await c2.QuerySingleOrDefaultAsync<(Guid Id, decimal Debit, decimal Credit)>(
            "SELECT id AS Id, total_debit AS Debit, total_credit AS Credit FROM journal_entries " +
            "WHERE reversal_of_id = @id", new { id = advance.JournalEntryId!.Value });
        Assert.NotEqual(Guid.Empty, reversal.Id);
        Assert.Equal(300m, reversal.Debit);
        Assert.Equal(300m, reversal.Credit);

        var editable = await _db.ShiftEditRepo.ListEditableAsync(shiftId);
        Assert.DoesNotContain(editable, l => l.DocId == advance.Id);

        var ops = new PayrollOperationsRepository(_db.Factory);
        Assert.Empty(await ops.ListDueAdvanceInstallmentsAsync(employeeId,
            new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30)));
        Assert.Empty(await ops.ListDueAdvanceInstallmentsAsync(employeeId,
            new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30), runId));
    }

    [Fact]
    public async Task Cancel_consumed_advance_is_rejected()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("V26-B5", "فرع الرفض");
        var treasury = await _db.CreateTreasuryAsync(actor.UserId, branch, "V26-T5", chart["1101"].Id);
        var employeeId = await _db.CreateEmployeeAsync("V26-E5", "موظف الرفض", branch);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var advance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury,
            ChargeAccountId = chart["5300"].Id, Amount = 300,
            DocDate = new DateTime(2026, 5, 1)
        }, actor.UserId);
        var plan = await repo.CreatePlanAsync(new EmployeeAdvancePlanInput
        {
            AdvanceId = advance.Id, Count = 3, FirstDueDate = new DateTime(2026, 6, 1)
        }, actor.UserId);

        var postedRunId = Guid.CreateVersion7();
        await using (var c = await _db.Factory.OpenAsync())
        {
            await c.ExecuteAsync(
                "INSERT INTO payroll_runs (id, status, salary_from, salary_to, variables_from, variables_to) " +
                "VALUES (@id, 'posted', '2026-06-01', '2026-06-30', '2026-06-01', '2026-06-30')",
                new { id = postedRunId });
            await c.ExecuteAsync(
                "INSERT INTO employee_advance_settlements (id, doc_no, branch_id, employee_id, advance_id, " +
                "installment_id, settle_date, amount, method, offset_account_id, credit_account_id, " +
                "payroll_run_id, origin) VALUES (@id, 'V26-ADS-2', @branch, @emp, @adv, @inst, " +
                "'2026-06-01', 100, 'payroll', @acc, @acc, @run, 'engine')",
                new
                {
                    id = Guid.CreateVersion7(), branch, emp = employeeId, adv = advance.Id,
                    inst = plan[0].Id, acc = chart["2210"].Id, run = postedRunId
                });
            await c.ExecuteAsync(
                "UPDATE employee_advance_installments SET paid_amount = 100, status = 'paid' WHERE id = @id",
                new { id = plan[0].Id });
        }

        var shiftId = await _db.OpenShiftAsync(branch, treasury, actor.UserId);
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEditRepo.DeleteLineAsync(new ShiftLineDeleteInput
            {
                ShiftId = shiftId, EntityType = "employee_advance", DocId = advance.Id
            }, actor.UserId));
        Assert.Equal("validation.advance_consumed_in_posted_run", ex.Code);

        await using var c2 = await _db.Factory.OpenAsync();
        Assert.Equal("posted", await c2.ExecuteScalarAsync<string>(
            "SELECT status FROM employee_advances WHERE id = @id", new { id = advance.Id }));
        Assert.Equal(0, await c2.ExecuteScalarAsync<int>(
            "SELECT COUNT(*)::int FROM journal_entries WHERE reversal_of_id = @id",
            new { id = advance.JournalEntryId!.Value }));
    }

    private static async Task<bool> HasColumnAsync(NpgsqlConnection c, string table, string column) =>
        await c.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM information_schema.columns " +
            "WHERE table_schema = 'public' AND table_name = @t AND column_name = @c)",
            new { t = table, c = column });
}

/// <summary>فيكستشر مستقل لهارنس 0256 (انظر تعليق الكلاس أعلاه).</summary>
public sealed class Cleanup0256Fixture
{
    public string? Phase1Error { get; private set; }
    public bool Phase2Success { get; private set; }
    public string? Phase2Error { get; private set; }
    public List<string> AppliedScripts { get; private set; } = new();

    public DatabaseOptions Options { get; }
    public NpgsqlConnectionFactory Factory { get; }
    public IMemoryCache Cache { get; }

    public Cleanup0256Fixture()
    {
        Options = new DatabaseOptions
        {
            ConnectionString = TestDb.AdminConnection,
            MigrationConnectionString = TestDb.AdminConnection,
            QaConnectionString = TestDb.AdminConnection,
            AutoMigrate = false
        };
        Reset();
        Factory = new NpgsqlConnectionFactory(Options);
        Cache = new MemoryCache(new MemoryCacheOptions());
        var phase1 = new MigrationRunner(Options).Run();
        Phase1Error = phase1.Success ? null : phase1.Error;
        SeedPayrollPayableDefault().GetAwaiter().GetResult();
        var phase2 = new MigrationRunner(Options).Run();
        Phase2Success = phase2.Success;
        Phase2Error = phase2.Error;
        AppliedScripts = new MigrationRunner(Options).GetAppliedScripts()
            .Select(x => x.Name).ToList();
        if (!Phase2Success)
            throw new InvalidOperationException("Cleanup0256 migrations failed: " + Phase2Error);
        Seed().GetAwaiter().GetResult();
    }

    private void Reset()
    {
        using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        connection.Open();
        connection.Execute("DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;");
    }

    private async Task SeedPayrollPayableDefault()
    {
        await using var connection = await Factory.OpenAsync();
        var accountId = Guid.CreateVersion7();
        await connection.ExecuteAsync(
            "INSERT INTO accounts (id, code, name_ar, path, account_type) " +
            "VALUES (@id, '9999', 'حساب اختبار للترحيل', '/9999/', 'liability_payable'); " +
            "INSERT INTO posting_defaults (setting_key, account_id) VALUES ('payroll_payable', @id) " +
            "ON CONFLICT (setting_key) DO UPDATE SET account_id = EXCLUDED.account_id;",
            new { id = accountId });
    }

    private async Task Seed()
    {
        var seeder = new DataSeeder(new SettingsRepository(Factory), new UserRepository(Factory),
            new PasswordHasher(), new BootstrapOptions { SuperAdminPassword = TestDb.AdminPassword },
            NullLogger<DataSeeder>.Instance);
        await seeder.SeedAsync();
    }

    public PermissionService Permissions() =>
        new(new PermissionRepository(Factory), Cache);

    public AuditService Audit() => new(new AuditRepository(Factory));

    public EmployeeAdvanceService AdvanceService() =>
        new(new EmployeeAdvanceRepository(Factory), Permissions(), Audit(),
            new AccountingSettingsRepository(Factory), new PayrollConfigurationRepository(Factory));

    public AccountingSettingsService AccountingSettings() => new(
        new AccountingSettingsRepository(Factory), new AccountRepository(Factory),
        new JournalRepository(Factory), AccountService(), Permissions(), Audit(),
        new PayrollConfigurationRepository(Factory));

    public AccountService AccountService() =>
        new(new AccountRepository(Factory), Permissions(), Audit());

    public ShiftEditRepository ShiftEditRepo => new(Factory);

    public async Task<ActorContext> AdminActorAsync()
    {
        var admin = await new UserRepository(Factory).GetAuthByUsernameAsync("admin")
                    ?? throw new InvalidOperationException("Seed admin missing");
        return new ActorContext
        {
            UserId = admin.Id, Username = admin.Username, Name = admin.Name,
            IsAdmin = true, IsSuperAdmin = true, Language = "ar",
            AllowedBranchIds = Array.Empty<Guid>(), TraceId = "test-trace"
        };
    }

    public async Task<Guid> CreateBranchAsync(string code, string nameAr)
    {
        var branch = await new BranchRepository(Factory).CreateAsync(
            new BranchInput { Code = code, NameAr = nameAr });
        return branch.Id;
    }

    public async Task<Guid> CreateTreasuryAsync(Guid userId, Guid branchId, string code, Guid accountId)
    {
        var treasuryId = Guid.CreateVersion7();
        await new TreasuryRepository(Factory).CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branchId, Code = code, NameAr = "خزينة " + code,
            TreasuryType = TreasuryTypes.Cash, AccountId = accountId
        }, userId);
        return treasuryId;
    }

    public async Task<Guid> CreateEmployeeAsync(string code, string nameAr, Guid branchId)
    {
        var employeeId = Guid.CreateVersion7();
        var admin = await AdminActorAsync();
        await new EmployeeRepository(Factory).CreateAsync(employeeId, new EmployeeInput
        {
            Code = code, NameAr = nameAr, BranchId = branchId
        }, admin.UserId);
        return employeeId;
    }

    public async Task<Dictionary<string, Account>> SeedAccountingAsync()
    {
        var actor = await AdminActorAsync();
        await AccountingSettings().LoadDefaultTreeAsync(actor);
        var accounts = await new AccountRepository(Factory).ListAllAsync(true);
        return accounts.ToDictionary(a => a.Code, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<JournalEntry> PostBalancedEntryAsync(Guid branchId, DateTime date,
        Guid debitAccount, Guid creditAccount, decimal amount)
    {
        var actor = await AdminActorAsync();
        var service = new JournalEntryService(new JournalEntryRepository(Factory),
            new JournalPostingRepository(Factory), new AccountRepository(Factory),
            new JournalRepository(Factory), Permissions(), Audit());
        var journal = await new JournalRepository(Factory).GetByCodeAsync("GEN")
                      ?? throw new InvalidOperationException("Journal missing: GEN");
        var detail = await service.CreateAsync(actor, new JournalEntryInput
        {
            JournalId = journal.Id, BranchId = branchId, EntryDate = date,
            Description = "قيد اختبار",
            Lines =
            {
                new JournalEntryLineInput { AccountId = debitAccount, Debit = amount },
                new JournalEntryLineInput { AccountId = creditAccount, Credit = amount }
            }
        });
        return await service.PostAsync(actor, detail.Header.Id);
    }

    public async Task<Guid> OpenShiftAsync(Guid branchId, Guid treasuryId, Guid userId)
    {
        var shiftId = Guid.CreateVersion7();
        await using var connection = await Factory.OpenAsync();
        await connection.ExecuteAsync(
            "INSERT INTO cashier_shifts (id, branch_id, treasury_id, user_id, code, opened_at, status) " +
            "VALUES (@id, @branch, @treasury, @user, @code, now(), 'open')",
            new { id = shiftId, branch = branchId, treasury = treasuryId, user = userId, code = "V26-SH-" + shiftId.ToString("N")[..8] });
        return shiftId;
    }
}
