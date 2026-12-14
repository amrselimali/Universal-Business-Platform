using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0290 على قاعدة حقيقية بعد كل الترحيلات: قاعدة تصنيف تحتسب سطور الخدمات
/// وتُسجّل نطاقها في الدفتر، ولا تُفرّج تنفيذاً أقدم من تاريخ سريانها،
/// وقاعدة الصنف تتغلب عليها، واستثناء الموظف على التصنيف يغيّر النسبة،
/// والمعاينة تُحصي النطاق قبل الحفظ، والتصنيف عليه قاعدة لا يُحذف.
/// </summary>
public sealed class PayrollCommissionCategoryDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollCommissionCategoryDbTests(TestDb db) => _db = db;

    private PayrollCommissionRepository Repo() => new(_db.Factory);

    private PayrollCommissionService CommissionService() =>
        new(Repo(), _db.Permissions(), new PayrollAuditWriter(new AuditService(_db.AuditRepo)));

    private ItemCategoryService CategoryService() =>
        new(_db.ItemCategoryRepo, _db.Permissions(), new AuditService(_db.AuditRepo));

    private async Task<Guid> SqlGuidAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(sql, parameters);
    }

    private async Task SqlAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private sealed record Seed(Guid BranchId, Guid EmployeeId, Guid CustomerId,
        Guid WarehouseId, Guid CategoryId);

    private async Task<Seed> SeedAsync(string code)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync(code, $"فرع {code}");
        var warehouse = await _db.CreateWarehouseAsync(code + "-W", $"مخزن {code}", branch);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = code + "-1", NameAr = $"موظف {code}", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = code + "-C", NameAr = $"عميل {code}" });
        var categoryId = await SqlGuidAsync("""
            INSERT INTO item_categories (id, code, name_ar)
            VALUES (@id, @code, @name) RETURNING id
            """, new { id = Guid.CreateVersion7(), code = code + "_CAT", name = $"تصنيف {code}" });
        var payrollItemId = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, @code, 'عمولة تنفيذ', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7(), code = code + "_COMM" });
        await SqlAsync("""
            UPDATE payroll_commission_settings
            SET is_enabled = true, payroll_item_id = @item WHERE id = 1
            """, new { item = payrollItemId });
        return new Seed(branch, employeeId, customer.Id, warehouse, categoryId);
    }

    private async Task<Guid> ExecutionAsync(Seed seed, string itemCode, DateOnly date,
        decimal revenue)
    {
        var item = await _db.CreateItemAsync(itemCode, "صنف " + itemCode);
        await SqlAsync("""
            UPDATE items SET category_id = @category, item_type = 'SERVICE' WHERE id = @id
            """, new { category = seed.CategoryId, id = item.Id });
        var bookingId = await SqlGuidAsync("""
            INSERT INTO bookings (id, branch_id, booking_date, status, customer_id,
                assigned_employee_id, total_amount, deposit_amount)
            VALUES (@id, @branch, @date, 'confirmed', @customer, @employee, @total, @total)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, date,
            customer = seed.CustomerId, employee = seed.EmployeeId, total = revenue
        });
        var lineId = await SqlGuidAsync("""
            INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, net_amount, tax_amount,
                total_amount, operation_type, employee_id)
            VALUES (@id, @booking, 1, @item, @unit, @warehouse, 1,
                    @revenue, @revenue, 0, @revenue, 'normal', @employee)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), booking = bookingId, item = item.Id,
            unit = item.BaseUnitId, warehouse = seed.WarehouseId, revenue,
            employee = seed.EmployeeId
        });
        var executionId = await SqlGuidAsync("""
            INSERT INTO booking_executions (id, branch_id, execution_date, booking_id,
                status, is_reversed)
            VALUES (@id, @branch, @date, @booking, 'posted', false) RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, date, booking = bookingId
        });
        await SqlAsync("""
            INSERT INTO booking_execution_lines (id, execution_id, booking_line_id,
                item_id, unit_id, warehouse_id, quantity, meter_units, employee_id,
                unit_price, net_amount, tax_amount, total_amount)
            VALUES (@id, @execution, @line, @item, @unit, @warehouse, 1,
                    0, @employee, @revenue, @revenue, 0, @revenue)
            """, new
        {
            id = Guid.CreateVersion7(), execution = executionId, line = lineId,
            item = item.Id, unit = item.BaseUnitId, warehouse = seed.WarehouseId,
            employee = seed.EmployeeId, revenue
        });
        return item.Id;
    }

    private async Task<Guid> RunAsync(DateOnly from, DateOnly to) =>
        await SqlGuidAsync("""
            INSERT INTO payroll_runs (id, status, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'draft', @from, @to, @from, @to) RETURNING id
            """, new { id = Guid.CreateVersion7(), from, to });

    private static readonly DateOnly ExecutionDate = new(2026, 12, 1);

    private static PayrollCommissionCategoryRule CategoryRule(Seed seed,
        DateOnly effectiveFrom, decimal profitPercent = 100m, decimal employeePercent = 10m) =>
        new()
        {
            CategoryId = seed.CategoryId, Method = PayrollCommissionMethods.Revenue,
            ProfitPercent = profitPercent, EmployeePercent = employeePercent,
            IsActive = true, EffectiveFrom = effectiveFrom
        };

    [Fact]
    public async Task Category_rule_computes_service_lines_and_records_its_scope()
    {
        var seed = await SeedAsync("C1A");
        await ExecutionAsync(seed, "C1A-ITEM", ExecutionDate, 1000m);
        var repo = Repo();
        await repo.SaveCategoryRuleAsync(CategoryRule(seed, ExecutionDate), null);

        var engine = new PayrollCommissionEngine(repo);
        var runId = await RunAsync(ExecutionDate, ExecutionDate);
        var result = await engine.CalculateForRunAsync(runId, seed.EmployeeId,
            seed.BranchId, ExecutionDate, ExecutionDate);

        // إيراد 1000 × ربح 100٪ × نسبة 10٪ = 100.
        Assert.Equal(100m, result.Amount);
        Assert.Equal(1, result.IncludedCount);
        var entry = Assert.Single(await repo.ListEntriesAsync("included", seed.BranchId));
        Assert.Equal(PayrollCommissionScopes.Category, entry.RuleScope);
        Assert.Equal(seed.CategoryId, entry.CategoryId);
        Assert.NotNull(entry.CategoryNameAr);
        Assert.Equal(100m, entry.Amount);
    }

    [Fact]
    public async Task Category_rule_never_releases_executions_before_its_effective_date()
    {
        var seed = await SeedAsync("C1B");
        await ExecutionAsync(seed, "C1B-ITEM", ExecutionDate, 1000m);
        var repo = Repo();
        await repo.SaveCategoryRuleAsync(CategoryRule(seed, ExecutionDate.AddDays(1)), null);

        var engine = new PayrollCommissionEngine(repo);
        var runId = await RunAsync(ExecutionDate, ExecutionDate);
        var result = await engine.CalculateForRunAsync(runId, seed.EmployeeId,
            seed.BranchId, ExecutionDate, ExecutionDate);

        Assert.Equal(0m, result.Amount);
        Assert.Equal(1, result.HeldUnlistedCount);
        var entry = Assert.Single(await repo.ListEntriesAsync("held_unlisted", seed.BranchId));
        Assert.Equal(0m, entry.Amount);
        Assert.Null(entry.RuleScope);
    }

    [Fact]
    public async Task Item_rule_beats_the_category_rule_in_the_ledger()
    {
        var seed = await SeedAsync("C1C");
        var itemId = await ExecutionAsync(seed, "C1C-ITEM", ExecutionDate, 1000m);
        var repo = Repo();
        await repo.SaveCategoryRuleAsync(CategoryRule(seed, ExecutionDate,
            employeePercent: 40m), null);
        await repo.SaveRuleAsync(new PayrollCommissionItemRule
        {
            ItemId = itemId, Method = PayrollCommissionMethods.Revenue,
            ProfitPercent = 50m, EmployeePercent = 20m, IsActive = true
        }, null);

        var engine = new PayrollCommissionEngine(repo);
        var runId = await RunAsync(ExecutionDate, ExecutionDate);
        var result = await engine.CalculateForRunAsync(runId, seed.EmployeeId,
            seed.BranchId, ExecutionDate, ExecutionDate);

        // قاعدة الصنف: 1000 × 50٪ × 20٪ = 100، لا 400 من قاعدة التصنيف.
        Assert.Equal(100m, result.Amount);
        var entry = Assert.Single(await repo.ListEntriesAsync("included", seed.BranchId));
        Assert.Equal(PayrollCommissionScopes.Item, entry.RuleScope);
    }

    [Fact]
    public async Task Employee_category_exception_changes_the_category_rule_percent()
    {
        var seed = await SeedAsync("C1D");
        await ExecutionAsync(seed, "C1D-ITEM", ExecutionDate, 1000m);
        var repo = Repo();
        await repo.SaveCategoryRuleAsync(CategoryRule(seed, ExecutionDate), null);
        await repo.SaveCategoryExceptionAsync(new PayrollCommissionEmployeeCategoryException
        {
            EmployeeId = seed.EmployeeId, CategoryId = seed.CategoryId,
            EmployeePercent = 50m, IsActive = true
        }, null);

        var engine = new PayrollCommissionEngine(repo);
        var runId = await RunAsync(ExecutionDate, ExecutionDate);
        var result = await engine.CalculateForRunAsync(runId, seed.EmployeeId,
            seed.BranchId, ExecutionDate, ExecutionDate);

        Assert.Equal(500m, result.Amount);
        var entry = Assert.Single(await repo.ListEntriesAsync("included", seed.BranchId));
        Assert.Equal(50m, entry.EmployeePercent);
    }

    [Fact]
    public async Task Preview_counts_the_scope_before_any_rule_is_saved()
    {
        var seed = await SeedAsync("C1E");
        await ExecutionAsync(seed, "C1E-ITEM", ExecutionDate, 1000m);
        await ExecutionAsync(seed, "C1E-ITEM2", ExecutionDate.AddDays(-10), 500m);

        var impact = await Repo().PreviewCategoryRuleAsync(seed.CategoryId,
            ExecutionDate, PayrollCommissionRevenueBases.Net);

        // سطر واحد فقط داخل النطاق: التاريخ الأقدم من السريان خارج الحساب.
        Assert.Equal(1, impact.LinesCount);
        Assert.Equal(1, impact.EmployeesCount);
        Assert.Equal(1000m, impact.Revenue);
        Assert.Equal(0, impact.HeldCount);
    }

    [Fact]
    public async Task Category_with_a_commission_rule_cannot_be_deleted()
    {
        var seed = await SeedAsync("C1F");
        await Repo().SaveCategoryRuleAsync(CategoryRule(seed, ExecutionDate), null);
        var actor = await _db.AdminActorAsync();

        var exception = await Assert.ThrowsAsync<ValidationAppException>(async () =>
            await CategoryService().DeleteAsync(actor, seed.CategoryId));

        Assert.Equal("validation.category_in_use_commission", exception.Code);
    }

    [Fact]
    public async Task Category_rule_requires_an_effective_date()
    {
        var seed = await SeedAsync("C1G");
        var actor = await _db.AdminActorAsync();
        var rule = CategoryRule(seed, default);

        var exception = await Assert.ThrowsAsync<ValidationAppException>(async () =>
            await CommissionService().SaveCategoryRuleAsync(rule, actor));

        Assert.Equal("validation.payroll_commission_effective_from_required", exception.Code);
    }
}
