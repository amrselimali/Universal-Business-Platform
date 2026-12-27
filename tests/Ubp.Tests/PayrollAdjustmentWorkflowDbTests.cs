using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0303 — دورة عمل تسويات المرتبات: مسودة → معتمد → محسوب (برقم الدورة فلا
/// تدخل دورة أخرى)، وإلغاء المعتمد قبل الحساب، والبند إلزامي، والتعديل للمسودة فقط.
/// </summary>
public sealed class PayrollAdjustmentWorkflowDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollAdjustmentWorkflowDbTests(TestDb db) => _db = db;

    private static readonly DateOnly SalaryFrom = new(2026, 12, 1);
    private static readonly DateOnly SalaryTo = new(2026, 12, 31);

    private PayrollOperationsRepository Ops() => new(_db.Factory);

    private PayrollAdjustmentService Service() => new(Ops(), new EmployeeRepository(_db.Factory),
        new PayrollConfigurationRepository(_db.Factory),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache));

    private PayrollRunCalculationService RunService()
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

    private sealed record Seed(Guid BranchId, Guid EmployeeId, string EmployeeCode,
        string EmployeeName, Guid ItemId, string ItemCode);

    /// <summary>موظف بملف مرتبات معتمد وبند ثابت 1000 (استحقاق) — أساس سطر التسوية.</summary>
    private async Task<Seed> SeedAsync(string code)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync(code, $"فرع {code}");
        var employeeId = Guid.CreateVersion7();
        var employeeCode = code + "-1";
        var employeeName = $"موظف {code}";
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = employeeCode, NameAr = employeeName, BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        await ExecAsync("""
            INSERT INTO payroll_employee_profiles (employee_id, status) VALUES (@employeeId, 'approved')
            """, new { employeeId });
        var itemCode = code + "_ALLOW";
        var itemId = await GuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, @code, 'بدل ثابت', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7(), code = itemCode });
        await ExecAsync("""
            INSERT INTO payroll_employee_items (id, employee_id, payroll_item_id, is_active, amount)
            VALUES (@id, @employeeId, @itemId, true, 1000)
            """, new { id = Guid.CreateVersion7(), employeeId, itemId });
        return new Seed(branch, employeeId, employeeCode, employeeName, itemId, itemCode);
    }

    private async Task<Guid> RunAsync(Guid branchId, DateOnly from, DateOnly to) => await GuidAsync("""
        INSERT INTO payroll_runs (id, status, salary_from, salary_to, variables_from, variables_to, branch_id)
        VALUES (@id, 'draft', @from, @to, @from, @to, @branch) RETURNING id
        """, new { id = Guid.CreateVersion7(), from, to, branch = branchId });

    /// <summary>مبلغ سطر البند في نتيجة الدورة (خلية الموظف + التسويات المعتمدة على البند).</summary>
    private async Task<decimal> ItemAmountAsync(Guid runId, Guid employeeId, string itemCode)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(d.amount), 0) FROM payroll_result_details d
            JOIN payroll_results r ON r.id = d.payroll_result_id
            WHERE r.payroll_run_id = @runId AND r.employee_id = @employeeId
              AND upper(d.item_code) = upper(@itemCode)
            """, new { runId, employeeId, itemCode });
    }

    private async Task<PayrollAdjustment> ReloadAsync(Guid id)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.QuerySingleAsync<PayrollAdjustment>("""
            SELECT id AS Id, employee_id AS EmployeeId, payroll_item_id AS PayrollItemId,
                amount AS Amount, effective_date AS EffectiveDate, status AS Status,
                calculated_in_run_id AS CalculatedInRunId, reason AS Reason
            FROM payroll_adjustments WHERE id = @id
            """, new { id });
    }

    private async Task<Guid> ApprovedAdjustmentAsync(Seed seed, decimal amount, DateOnly date)
    {
        var ops = Ops();
        var id = await ops.CreateAdjustmentAsync(new PayrollAdjustment
        {
            Id = Guid.CreateVersion7(), EmployeeId = seed.EmployeeId, PayrollItemId = seed.ItemId,
            Amount = amount, EffectiveDate = date, Reason = "تسوية اختبار"
        });
        Assert.True(await ops.ApproveAdjustmentAsync(id));
        return id;
    }

    [Fact]
    public async Task Approved_adjustment_enters_the_item_line_and_is_marked_calculated()
    {
        var seed = await SeedAsync("ADJ1");
        var adjustmentId = await ApprovedAdjustmentAsync(seed, 200m, new DateOnly(2026, 12, 10));
        var runId = await RunAsync(seed.BranchId, SalaryFrom, SalaryTo);
        var actor = await _db.AdminActorAsync();

        await RunService().CalculateRunAsync(runId, "test-adjustment", actor, new[] { seed.BranchId });

        // 1000 خلية البند + 200 التسوية في سطر البند نفسه.
        Assert.Equal(1200m, await ItemAmountAsync(runId, seed.EmployeeId, seed.ItemCode));
        var after = await ReloadAsync(adjustmentId);
        Assert.Equal(PayrollAdjustmentStatuses.Calculated, after.Status);
        Assert.Equal(runId, after.CalculatedInRunId);
    }

    [Fact]
    public async Task Calculated_adjustment_never_enters_another_run()
    {
        var seed = await SeedAsync("ADJ2");
        var adjustmentId = await ApprovedAdjustmentAsync(seed, 200m, new DateOnly(2026, 12, 10));
        var actor = await _db.AdminActorAsync();
        var service = RunService();
        var firstRun = await RunAsync(seed.BranchId, SalaryFrom, SalaryTo);
        await service.CalculateRunAsync(firstRun, "test-adjustment", actor, new[] { seed.BranchId });

        // دورة تالية تغطي نفس التاريخ: التسوية محسوبة فلا تدخلها.
        var secondRun = await RunAsync(seed.BranchId, SalaryFrom, SalaryTo);
        await service.CalculateRunAsync(secondRun, "test-adjustment", actor, new[] { seed.BranchId });
        Assert.Equal(1000m, await ItemAmountAsync(secondRun, seed.EmployeeId, seed.ItemCode));
        Assert.Empty(await Ops().ListAdjustmentsAsync(SalaryFrom, SalaryTo, seed.EmployeeId));

        var after = await ReloadAsync(adjustmentId);
        Assert.Equal(PayrollAdjustmentStatuses.Calculated, after.Status);
        Assert.Equal(firstRun, after.CalculatedInRunId);
    }

    [Fact]
    public async Task Recalculating_the_same_run_keeps_its_own_adjustment()
    {
        var seed = await SeedAsync("ADJ3");
        await ApprovedAdjustmentAsync(seed, 200m, new DateOnly(2026, 12, 10));
        var actor = await _db.AdminActorAsync();
        var service = RunService();
        var runId = await RunAsync(seed.BranchId, SalaryFrom, SalaryTo);
        await service.CalculateRunAsync(runId, "test-adjustment", actor, new[] { seed.BranchId });

        // إعادة حساب الدورة نفسها: تسويتها المحسوبة عليها تُقرأ مرة أخرى فلا تفقد.
        await service.CalculateRunAsync(runId, "test-adjustment", actor, new[] { seed.BranchId });
        Assert.Equal(1200m, await ItemAmountAsync(runId, seed.EmployeeId, seed.ItemCode));
    }

    [Fact]
    public async Task Cancelled_approved_adjustment_is_never_calculated()
    {
        var seed = await SeedAsync("ADJ4");
        var adjustmentId = await ApprovedAdjustmentAsync(seed, 200m, new DateOnly(2026, 12, 10));
        Assert.True(await Ops().CancelAdjustmentAsync(adjustmentId));
        Assert.Equal(PayrollAdjustmentStatuses.Cancelled, (await ReloadAsync(adjustmentId)).Status);
        // المعتمد لا يُلغى مرتين، والمحسوب لا يُلغى.
        Assert.False(await Ops().CancelAdjustmentAsync(adjustmentId));

        var runId = await RunAsync(seed.BranchId, SalaryFrom, SalaryTo);
        await RunService().CalculateRunAsync(runId, "test-adjustment", await _db.AdminActorAsync(), new[] { seed.BranchId });
        Assert.Equal(1000m, await ItemAmountAsync(runId, seed.EmployeeId, seed.ItemCode));
        Assert.Equal(PayrollAdjustmentStatuses.Cancelled, (await ReloadAsync(adjustmentId)).Status);
    }

    [Fact]
    public async Task Service_rejects_saving_an_adjustment_without_an_item()
    {
        var seed = await SeedAsync("ADJ5");
        var actor = await _db.AdminActorAsync();
        var draft = new PayrollAdjustment
        {
            Id = Guid.CreateVersion7(), EmployeeId = seed.EmployeeId, PayrollItemId = null,
            Amount = 50m, EffectiveDate = new DateOnly(2026, 12, 5), Reason = "بدون بند",
            EmployeeCode = seed.EmployeeCode, EmployeeNameAr = seed.EmployeeName
        };
        var error = await Assert.ThrowsAsync<ValidationAppException>(
            () => Service().CreateAsync(draft, actor));
        Assert.Equal("validation.payroll_adjustment_item_required", error.Code);
    }

    [Fact]
    public async Task Service_rejects_editing_an_approved_adjustment()
    {
        var seed = await SeedAsync("ADJ6");
        var actor = await _db.AdminActorAsync();
        var service = Service();
        var id = await service.CreateAsync(new PayrollAdjustment
        {
            Id = Guid.CreateVersion7(), EmployeeId = seed.EmployeeId, PayrollItemId = seed.ItemId,
            Amount = 100m, EffectiveDate = new DateOnly(2026, 12, 5), Reason = "تسوية",
            EmployeeCode = seed.EmployeeCode, EmployeeNameAr = seed.EmployeeName
        }, actor);
        Assert.True(await service.ApproveAsync(id, actor));

        var error = await Assert.ThrowsAsync<ValidationAppException>(() => service.UpdateAsync(
            new PayrollAdjustment
            {
                Id = id, EmployeeId = seed.EmployeeId, PayrollItemId = seed.ItemId,
                Amount = 150m, EffectiveDate = new DateOnly(2026, 12, 5), Reason = "تعديل",
                EmployeeCode = seed.EmployeeCode, EmployeeNameAr = seed.EmployeeName
            }, actor));
        Assert.Equal("validation.payroll_adjustment_draft_only", error.Code);
        Assert.Equal(100m, (await ReloadAsync(id)).Amount);
    }

    [Fact]
    public async Task Service_rejects_an_employee_whose_name_does_not_match_the_code()
    {
        var seed = await SeedAsync("ADJ7");
        var actor = await _db.AdminActorAsync();
        var error = await Assert.ThrowsAsync<ValidationAppException>(() => Service().CreateAsync(
            new PayrollAdjustment
            {
                Id = Guid.CreateVersion7(), EmployeeId = seed.EmployeeId, PayrollItemId = seed.ItemId,
                Amount = 100m, EffectiveDate = new DateOnly(2026, 12, 5), Reason = "تسوية",
                EmployeeCode = seed.EmployeeCode, EmployeeNameAr = "اسم آخر تماماً"
            }, actor));
        Assert.Equal("validation.payroll_adjustment_employee_mismatch", error.Code);
    }

    [Fact]
    public async Task Adjustment_on_inactive_item_stays_approved_then_enters_next_run()
    {
        var seed = await SeedAsync("ADJ8");
        // البند غير مفعّل للموظف في الدورة الأولى: لا تدخل ولا تُستهلك.
        await ExecAsync("""
            UPDATE payroll_employee_items SET is_active = false
            WHERE employee_id = @employeeId AND payroll_item_id = @itemId
            """, new { employeeId = seed.EmployeeId, itemId = seed.ItemId });
        var adjustmentId = await ApprovedAdjustmentAsync(seed, 200m, new DateOnly(2026, 12, 10));
        var actor = await _db.AdminActorAsync();
        var service = RunService();
        var firstRun = await RunAsync(seed.BranchId, SalaryFrom, SalaryTo);
        await service.CalculateRunAsync(firstRun, "test-adjustment", actor, new[] { seed.BranchId });
        Assert.Equal(0m, await ItemAmountAsync(firstRun, seed.EmployeeId, seed.ItemCode));
        var held = await ReloadAsync(adjustmentId);
        Assert.Equal(PayrollAdjustmentStatuses.Approved, held.Status);
        Assert.Null(held.CalculatedInRunId);

        // فُعّل البند، والدورة التالية في يناير: التسوية المعلّقة (سريانها
        // ديسمبر قبل فترة متغيرات يناير) تدخلها وتُعلَّم عليها.
        await ExecAsync("""
            UPDATE payroll_employee_items SET is_active = true
            WHERE employee_id = @employeeId AND payroll_item_id = @itemId
            """, new { employeeId = seed.EmployeeId, itemId = seed.ItemId });
        var secondRun = await RunAsync(seed.BranchId, new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31));
        await service.CalculateRunAsync(secondRun, "test-adjustment", actor, new[] { seed.BranchId });
        Assert.Equal(1200m, await ItemAmountAsync(secondRun, seed.EmployeeId, seed.ItemCode));
        var after = await ReloadAsync(adjustmentId);
        Assert.Equal(PayrollAdjustmentStatuses.Calculated, after.Status);
        Assert.Equal(secondRun, after.CalculatedInRunId);
    }

    [Fact]
    public async Task Future_adjustment_waits_for_its_run()
    {
        var seed = await SeedAsync("ADJ9");
        var adjustmentId = await ApprovedAdjustmentAsync(seed, 200m, new DateOnly(2027, 1, 10));
        var actor = await _db.AdminActorAsync();
        var service = RunService();
        var december = await RunAsync(seed.BranchId, SalaryFrom, SalaryTo);
        await service.CalculateRunAsync(december, "test-adjustment", actor, new[] { seed.BranchId });
        Assert.Equal(1000m, await ItemAmountAsync(december, seed.EmployeeId, seed.ItemCode));
        Assert.Equal(PayrollAdjustmentStatuses.Approved, (await ReloadAsync(adjustmentId)).Status);

        var january = await RunAsync(seed.BranchId, new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31));
        await service.CalculateRunAsync(january, "test-adjustment", actor, new[] { seed.BranchId });
        Assert.Equal(1200m, await ItemAmountAsync(january, seed.EmployeeId, seed.ItemCode));
        var after = await ReloadAsync(adjustmentId);
        Assert.Equal(PayrollAdjustmentStatuses.Calculated, after.Status);
        Assert.Equal(january, after.CalculatedInRunId);
    }
}
