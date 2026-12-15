using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0303 — إلغاء دورة بعد حسابها: تسوياتها المحسوبة ترجع «مسودة» وتُفرَّغ حقول
/// الحساب وتُسجَّل حركة returned_to_draft، وتُعتمد من جديد؛ وتسويات أي دورة
/// أخرى تبقى محسوبة كما هي.
/// </summary>
public sealed class PayrollAdjustmentRunCancelDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollAdjustmentRunCancelDbTests(TestDb db) => _db = db;

    private static readonly DateOnly SalaryFrom = new(2026, 12, 1);
    private static readonly DateOnly SalaryTo = new(2026, 12, 31);

    private PayrollOperationsRepository Ops() => new(_db.Factory);

    private PayrollRunCalculationService Calculation()
    {
        var config = new PayrollConfigurationRepository(_db.Factory);
        var calculator = new PayrollEmployeeCalculator(
            new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(),
                new PayrollFormulaService()),
            new PayrollCalculationEngines(), new PayrollExpressionEvaluator());
        var providers = new PayrollDataProviderService(new IPayrollDataProvider[]
        {
            new BookingsPayrollDataProvider(_db.Factory),
            new BookingLinesPayrollDataProvider(_db.Factory),
            new ExecutionPayrollDataProvider(_db.Factory),
            new MeterAdjustmentPayrollDataProvider(_db.Factory)
        }, config);
        var settings = new SettingsService(new SettingsRepository(_db.Factory),
            new AuditRepository(_db.Factory),
            new PermissionService(new PermissionRepository(_db.Factory), _db.Cache), _db.Cache);
        return new PayrollRunCalculationService(
            new PayrollRunRepository(_db.Factory),
            new PayrollFoundationRepository(_db.Factory), config, Ops(),
            new PayrollStatutoryRepository(_db.Factory),
            new PayrollOpeningBalanceRepository(_db.Factory),
            new EmployeeRepository(_db.Factory), calculator,
            new PayrollAllocationService(new PayrollAllocationRepository(_db.Factory)),
            new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
            new EmployeeAdvanceRepository(_db.Factory), new PayrollPolicyResolver(),
            providers, settings);
    }

    private PayrollRunService RunManagement()
    {
        var permissions = new PermissionService(new PermissionRepository(_db.Factory), _db.Cache);
        var audit = new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory)));
        var posting = new PayrollPostingService(new PayrollRunRepository(_db.Factory),
            new EmployeeRepository(_db.Factory), new JournalRepository(_db.Factory),
            new JournalEntryRepository(_db.Factory), new JournalPostingRepository(_db.Factory),
            new AccountingSettingsRepository(_db.Factory), new EmployeeAdvanceRepository(_db.Factory),
            permissions, audit, _db.Factory);
        return new PayrollRunService(new PayrollRunRepository(_db.Factory), new PayrollRunWorkflow(),
            permissions, audit, new EmployeeRepository(_db.Factory),
            new AccountingSettingsRepository(_db.Factory), new TreasuryRepository(_db.Factory),
            new PayrollPaymentPostingRepository(_db.Factory), posting, _db.Factory,
            new PayrollConfigurationRepository(_db.Factory), new BranchRepository(_db.Factory));
    }

    private async Task ExecAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<Guid> GuidAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(sql, parameters);
    }

    private sealed record Seed(Guid BranchId, Guid EmployeeId, Guid ItemId);

    private async Task<Seed> SeedAsync(string code)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync(code, $"فرع {code}");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = code + "-1", NameAr = $"موظف {code}", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        await ExecAsync("""
            INSERT INTO payroll_employee_profiles (employee_id, status) VALUES (@employeeId, 'approved')
            """, new { employeeId });
        var itemId = await GuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, @code, 'بدل ثابت', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7(), code = code + "_ALLOW" });
        await ExecAsync("""
            INSERT INTO payroll_employee_items (id, employee_id, payroll_item_id, is_active, amount)
            VALUES (@id, @employeeId, @itemId, true, 1000)
            """, new { id = Guid.CreateVersion7(), employeeId, itemId });
        return new Seed(branch, employeeId, itemId);
    }

    private async Task<Guid> RunAsync(Guid branchId) => await GuidAsync("""
        INSERT INTO payroll_runs (id, status, salary_from, salary_to, variables_from, variables_to, branch_id)
        VALUES (@id, 'draft', @from, @to, @from, @to, @branch) RETURNING id
        """, new { id = Guid.CreateVersion7(), from = SalaryFrom, to = SalaryTo, branch = branchId });

    private async Task<Guid> CalculatedAdjustmentAsync(Seed seed, decimal amount)
    {
        var ops = Ops();
        var id = await ops.CreateAdjustmentAsync(new PayrollAdjustment
        {
            Id = Guid.CreateVersion7(), EmployeeId = seed.EmployeeId, PayrollItemId = seed.ItemId,
            Amount = amount, EffectiveDate = new DateOnly(2026, 12, 10), Reason = "تسوية إلغاء الدورة"
        });
        Assert.True(await ops.ApproveAdjustmentAsync(id));
        return id;
    }

    private async Task<PayrollAdjustment> ReloadAsync(Guid id)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.QuerySingleAsync<PayrollAdjustment>("""
            SELECT id AS Id, status AS Status, calculated_in_run_id AS CalculatedInRunId,
                calculated_at AS CalculatedAt, amount AS Amount
            FROM payroll_adjustments WHERE id = @id
            """, new { id });
    }

    private async Task CancelRunAsync(Guid runId, Ubp.Core.Security.ActorContext actor)
    {
        var runs = new PayrollRunRepository(_db.Factory);
        var service = RunManagement();
        var run = await runs.GetAsync(runId) ?? throw new InvalidOperationException("run missing");
        // دورة محسوبة تُمرَّر «تحتاج تصحيحاً» أولاً — مسار الإلغاء المعتمد في سير العمل.
        if (string.Equals(run.Status, PayrollRunStatuses.Calculated, StringComparison.OrdinalIgnoreCase))
            run = await service.TransitionAsync(runId, run.Version, PayrollRunStatuses.NeedsCorrection,
                null, actor);
        await service.TransitionAsync(runId, run.Version, PayrollRunStatuses.Cancelled, null, actor);
    }

    [Fact]
    public async Task Cancelling_the_run_returns_its_adjustments_to_draft()
    {
        var seed = await SeedAsync("ACN1");
        var adjustmentId = await CalculatedAdjustmentAsync(seed, 200m);
        var actor = await _db.AdminActorAsync();
        var runId = await RunAsync(seed.BranchId);
        await Calculation().CalculateRunAsync(runId, "test-cancel", actor, new[] { seed.BranchId });
        Assert.Equal(PayrollAdjustmentStatuses.Calculated, (await ReloadAsync(adjustmentId)).Status);

        await CancelRunAsync(runId, actor);

        var after = await ReloadAsync(adjustmentId);
        Assert.Equal(PayrollAdjustmentStatuses.Draft, after.Status);
        Assert.Null(after.CalculatedInRunId);
        Assert.Null(after.CalculatedAt);
        // تُعتمد من جديد بلا منع، وتُسجَّل الحركة في سجل التدقيق برقم الدورة.
        Assert.True(await Ops().ApproveAdjustmentAsync(adjustmentId));
        var audit = await Ops().ListAdjustmentAuditAsync(adjustmentId);
        var returned = Assert.Single(audit.Where(x => x.Action == PayrollAdjustmentAuditActions.ReturnedToDraft));
        Assert.Equal(runId, returned.PayrollRunId);
        Assert.Contains(audit, x => x.Action == PayrollAdjustmentAuditActions.Created);
    }

    [Fact]
    public async Task Cancelling_a_run_does_not_touch_another_runs_adjustments()
    {
        var first = await SeedAsync("ACN2");
        var second = await SeedAsync("ACN3");
        var firstAdjustment = await CalculatedAdjustmentAsync(first, 150m);
        var secondAdjustment = await CalculatedAdjustmentAsync(second, 250m);
        var actor = await _db.AdminActorAsync();
        var calculation = Calculation();
        var firstRun = await RunAsync(first.BranchId);
        await calculation.CalculateRunAsync(firstRun, "test-cancel", actor, new[] { first.BranchId });
        var secondRun = await RunAsync(second.BranchId);
        await calculation.CalculateRunAsync(secondRun, "test-cancel", actor, new[] { second.BranchId });

        await CancelRunAsync(firstRun, actor);

        Assert.Equal(PayrollAdjustmentStatuses.Draft, (await ReloadAsync(firstAdjustment)).Status);
        var untouched = await ReloadAsync(secondAdjustment);
        Assert.Equal(PayrollAdjustmentStatuses.Calculated, untouched.Status);
        Assert.Equal(secondRun, untouched.CalculatedInRunId);
    }
}
