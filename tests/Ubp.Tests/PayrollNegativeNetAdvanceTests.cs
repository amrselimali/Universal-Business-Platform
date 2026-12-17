using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// الصافي السالب (0313): لا يوقف حساب الدورة، ويتحول سلفة على الموظف مصدرها
/// الدورة وتُرحَّل للدورة القادمة — بلا تكرار بإعادة الحساب، وتُلغى مع إلغاء
/// الدورة، ودورات التسوية مستثناة، والصرف يستثنيها.
/// </summary>
public sealed partial class PayrollNegativeNetAdvanceTests : IClassFixture<PayrollNegativeNetFixture>
{
    private readonly PayrollNegativeNetFixture _db;

    public PayrollNegativeNetAdvanceTests(PayrollNegativeNetFixture db) => _db = db;

    private PayrollConfigurationRepository ConfigRepo() => new(_db.Factory);
    private PayrollFoundationRepository FoundationRepo() => new(_db.Factory);
    private EmployeeRepository EmployeeRepo() => new(_db.Factory);
    private PayrollRunRepository RunRepo() => new(_db.Factory);
    private PayrollOperationsRepository OpsRepo() => new(_db.Factory);
    private PayrollStatutoryRepository StatutoryRepo() => new(_db.Factory);
    private PermissionService Permissions() => new(new PermissionRepository(_db.Factory), _db.Cache);
    private PayrollAuditWriter Audit() =>
        new(new AuditService(new AuditRepository(_db.Factory)));

    private static PayrollEmployeeCalculator Calculator() => new(
        new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(), new PayrollFormulaService()),
        new PayrollCalculationEngines(), new PayrollExpressionEvaluator());

    private PayrollValidationService Validation() =>
        new(new PayrollValidationRepository(_db.Factory), Permissions(), Audit());

    private PayrollDataProviderService ProviderService() => new(
        new IPayrollDataProvider[]
        {
            new BookingsPayrollDataProvider(_db.Factory),
            new BookingLinesPayrollDataProvider(_db.Factory),
            new ExecutionPayrollDataProvider(_db.Factory),
            new MeterAdjustmentPayrollDataProvider(_db.Factory)
        }, ConfigRepo());

    private SettingsService Settings() => new(new SettingsRepository(_db.Factory),
        new AuditRepository(_db.Factory), Permissions(), _db.Cache);

    /// <summary>خدمة الحساب بخدمة الفحوصات: تقريب الصافي (0294) مفعّل بخطوة 5 افتراضياً
    /// — وهو ما كان يرمي «Payroll amounts cannot be negative» قبل الإصلاح.</summary>
    private PayrollRunCalculationService RunService() => new(
        RunRepo(), FoundationRepo(), ConfigRepo(), OpsRepo(), StatutoryRepo(),
        new PayrollOpeningBalanceRepository(_db.Factory), EmployeeRepo(), Calculator(),
        new PayrollAllocationService(new PayrollAllocationRepository(_db.Factory)),
        Audit(), new EmployeeAdvanceRepository(_db.Factory), new PayrollPolicyResolver(),
        ProviderService(), Settings(), validation: Validation());

    private PayrollRunService RunManagement()
    {
        var posting = new PayrollPostingService(new PayrollRunRepository(_db.Factory),
            new EmployeeRepository(_db.Factory), new JournalRepository(_db.Factory),
            new JournalEntryRepository(_db.Factory), new JournalPostingRepository(_db.Factory),
            new AccountingSettingsRepository(_db.Factory), new EmployeeAdvanceRepository(_db.Factory),
            Permissions(), Audit(), _db.Factory);
        return new PayrollRunService(new PayrollRunRepository(_db.Factory), new PayrollRunWorkflow(),
            Permissions(), Audit(), new EmployeeRepository(_db.Factory),
            new AccountingSettingsRepository(_db.Factory), new TreasuryRepository(_db.Factory),
            new PayrollPaymentPostingRepository(_db.Factory), posting, _db.Factory,
            new PayrollConfigurationRepository(_db.Factory), new BranchRepository(_db.Factory));
    }

    // ——— بذر ———

    /// <summary>موظف بعقد صافي (بلا راتب أساسي مفعّل) — حالة حبيبه: إجمالي 0 وخصم قائم.</summary>
    private async Task<Guid> CreateEmployeeAsync(string tag, Guid branch)
    {
        var actor = await _db.AdminActorAsync();
        var id = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
        {
            Code = "NNA-" + tag, NameAr = "موظف صافي سالب " + tag, BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        await FoundationRepo().SaveProfileAsync(id, new PayrollEmployeeProfileInput
        {
            Status = PayrollEmployeeStatuses.Approved
        });
        await FoundationRepo().AddContractAsync(new PayrollEmployeeContract
        {
            Id = Guid.CreateVersion7(), EmployeeId = id,
            EffectiveFrom = new DateOnly(2025, 1, 1), CurrencyCode = "EGP",
            GrossSalary = 0m, InsurableSalary = 0m, IsApproved = true
        }, actor.UserId);
        return id;
    }

    /// <summary>بند خصم السلفة (LOAN_DEDUCTION) — قسط السلفة يدخل الخصم من هذا البند.</summary>
    private async Task<Guid> AccountIdAsync(string settingKey)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(
            "SELECT account_id FROM posting_defaults WHERE setting_key = @settingKey",
            new { settingKey });
    }

    private async Task SeedLoanItemAsync()
    {
        // بند واحد على مستوى القاعدة: الاختبارات تتشارك الفيكستشر فيُزرع مرة واحدة.
        await using (var probe = await _db.Factory.OpenAsync())
            if (await probe.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM payroll_items WHERE code = 'LOAN_DEDUCTION'") > 0)
                return;
        var accountId = await AccountIdAsync("employee_advances");
        var itemId = await ConfigRepo().CreateItemAsync(new PayrollItem
        {
            Id = Guid.NewGuid(), Code = "LOAN_DEDUCTION", NameAr = "خصم سلف",
            CategoryCode = "deduction", Nature = PayrollItemNatures.Deduction,
            IsVariable = false, AffectsNetSalary = true, AccountId = accountId
        });
        await ConfigRepo().CreateFormulaAsync(new PayrollFormula
        {
            Id = Guid.NewGuid(), Code = "LOAN_F", NameAr = "خصم سلف", Expression = "LOAN_DEDUCTION"
        });
        await ConfigRepo().AddItemVersionAsync(new PayrollItemVersion
        {
            Id = Guid.NewGuid(), PayrollItemId = itemId,
            EffectiveFrom = new DateOnly(2020, 1, 1),
            CalculationType = "formula", FormulaCode = "LOAN_F", IsApproved = true
        });
    }

    private async Task ActivateItemAsync(Guid employeeId, string itemCode)
    {
        var actor = await _db.AdminActorAsync();
        await ConfigRepo().EnsureEmployeeItemsAsync(employeeId, actor.UserId);
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            UPDATE payroll_employee_items ei
               SET is_active = true
              FROM payroll_items pi
             WHERE pi.id = ei.payroll_item_id AND ei.employee_id = @employeeId
               AND pi.code = @itemCode
            """, new { employeeId, itemCode });
    }

    /// <summary>سلفة قائمة معتمدة بقسط مستحق 833.35 في فترة الدورة.</summary>
    private async Task SeedAdvanceInstallmentAsync(Guid employeeId, Guid branch, decimal amount,
        DateOnly dueDate)
    {
        await using var connection = await _db.Factory.OpenAsync();
        var charge = await connection.ExecuteScalarAsync<Guid>(
            "SELECT account_id FROM posting_defaults WHERE setting_key = 'payroll_payable'");
        var advanceId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO employee_advances
                (id, branch_id, doc_no, doc_date, employee_id, treasury_id, treasury_method_id,
                 charge_account_id, amount, status, notes)
            VALUES (@advanceId, @branch, @docNo, DATE '2025-12-01', @employeeId, NULL, NULL,
                    @charge, @amount, 'posted', 'سلفة قائمة للاختبار')
            """, new
        {
            advanceId, branch, docNo = "ADV-" + Guid.NewGuid().ToString("N")[..6],
            employeeId, charge, amount
        });
        await connection.ExecuteAsync("""
            INSERT INTO employee_advance_installments
                (id, advance_id, no, due_date, amount, paid_amount, status)
            VALUES (@id, @advanceId, 1, @dueDate, @amount, 0, 'open')
            """, new { id = Guid.CreateVersion7(), advanceId, dueDate, amount });
    }

    private async Task<Guid> CreateRunAsync(Guid branch, string runType = PayrollRunTypes.Regular)
    {
        var actor = await _db.AdminActorAsync();
        return await RunRepo().CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
            RunType = runType, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 1, 1), SalaryTo = new DateOnly(2026, 1, 31),
            VariablesFrom = new DateOnly(2026, 1, 1), VariablesTo = new DateOnly(2026, 1, 31)
        }, actor.UserId);
    }

    private async Task<IReadOnlyList<NegativeNetAdvanceRow>> AdvancesAsync(Guid runId) =>
        await RunRepo().ListNegativeNetAdvancesAsync(runId);

    private async Task<IReadOnlyList<PayrollResult>> ResultsAsync(Guid runId) =>
        await RunRepo().ListResultsAsync(runId);

    private async Task<IReadOnlyList<PayrollRunIssue>> IssuesAsync(Guid runId) =>
        await RunRepo().ListIssuesAsync(runId);

    private async Task<int> LiveInstallmentsAsync(Guid advanceId)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM employee_advance_installments " +
            "WHERE advance_id = @advanceId AND superseded_at IS NULL", new { advanceId });
    }

    // ——— الاختبارات ———

    [Fact]
    public async Task Zero_gross_with_deduction_calculates_and_becomes_advance()
    {
        var branch = await _db.CreateBranchAsync("NNA-B1", "فرع صافي سالب");
        var employeeId = await CreateEmployeeAsync("B1", branch);
        await SeedLoanItemAsync();
        await ActivateItemAsync(employeeId, "LOAN_DEDUCTION");
        await SeedAdvanceInstallmentAsync(employeeId, branch, 833.35m, new DateOnly(2026, 1, 15));
        var runId = await CreateRunAsync(branch);

        var summary = await RunService().CalculateRunAsync(runId, "test-negative-net",
            await _db.AdminActorAsync());

        // الحساب لم يفشل: موظف واحد محسوب، ولا ملاحظة فشل حساب.
        Assert.Equal(1, summary.CalculatedCount);
        Assert.Equal(0, summary.FailedCount);
        var result = Assert.Single(await ResultsAsync(runId));
        Assert.Equal(0m, result.GrossAmount);
        Assert.Equal(833.35m, result.DeductionsAmount);
        Assert.Equal(-833.35m, result.NetAmount);

        // سلفة مصدرها الدورة بقيمة الفرق السالب وقسط مستحق أول الشهر التالي.
        var advance = Assert.Single(await AdvancesAsync(runId));
        Assert.Equal(employeeId, advance.EmployeeId);
        Assert.Equal(833.35m, advance.Amount);
        Assert.Equal("draft", advance.Status);
        Assert.Equal(1, await LiveInstallmentsAsync(advance.Id));

        var issue = Assert.Single((await IssuesAsync(runId)).Where(x => x.Code == "PAYROLL_NET_NEGATIVE"));
        Assert.Equal(PayrollIssueSeverities.Warning, issue.Severity);
        Assert.Contains("سلفة", issue.Message);
    }

    [Fact]
    public async Task Recalculation_updates_the_same_advance_without_duplicating_it()
    {
        var branch = await _db.CreateBranchAsync("NNA-B2", "فرع إعادة الحساب");
        var employeeId = await CreateEmployeeAsync("B2", branch);
        await SeedLoanItemAsync();
        await ActivateItemAsync(employeeId, "LOAN_DEDUCTION");
        await SeedAdvanceInstallmentAsync(employeeId, branch, 833.35m, new DateOnly(2026, 1, 15));
        var runId = await CreateRunAsync(branch);

        await RunService().CalculateRunAsync(runId, "test-1", await _db.AdminActorAsync());
        var first = Assert.Single(await AdvancesAsync(runId));
        await RunService().CalculateRunAsync(runId, "test-2", await _db.AdminActorAsync());
        var second = Assert.Single(await AdvancesAsync(runId));

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(833.35m, second.Amount);
        // قسط حي واحد فقط: القديم أُحيل (superseded) لا حُذف ولا تكرر.
        Assert.Equal(1, await LiveInstallmentsAsync(second.Id));
        Assert.Single((await IssuesAsync(runId)).Where(x => x.Code == "PAYROLL_NET_NEGATIVE"));
    }
}
