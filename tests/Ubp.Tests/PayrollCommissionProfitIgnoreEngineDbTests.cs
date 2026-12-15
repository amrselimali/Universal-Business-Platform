using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0302 على المحرك نفسه: العلم «يتجاهل نسبة ربح الصنف» يُقيَّم على البند
/// المستهدف النهائي (بند استثناء التصنيف قبل بند القاعدة)، ويُقرأ في كل
/// حساب فيظهر أثره حتى لو ضُبط بعد حساب سابق في نفس الجلسة، وبند صافي
/// الربح يبقى على نسبة ربح المنتج والسقف نسبة من الإيراد.
/// </summary>
public sealed class PayrollCommissionProfitIgnoreEngineDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollCommissionProfitIgnoreEngineDbTests(TestDb db) => _db = db;

    private PayrollCommissionRepository Repo() => new(_db.Factory);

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
        Guid WarehouseId, Guid CategoryId, Guid RevenueItemId, Guid ProfitItemId);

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
        var general = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, @code, 'عمولة عامة', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7(), code = code + "_GEN" });
        var revenueItem = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, @code, 'عمولة إيراد', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7(), code = code + "_REV" });
        var profitItem = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, @code, 'عمولة صافي ربح', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7(), code = code + "_NET" });
        await SqlAsync("""
            UPDATE payroll_commission_settings
            SET is_enabled = true, payroll_item_id = @item WHERE id = 1
            """, new { item = general });
        return new Seed(branch, employeeId, customer.Id, warehouse, categoryId,
            revenueItem, profitItem);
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
                    @revenue, @revenue, 0, @revenue, 'normal', @employee) RETURNING id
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

    [Fact]
    public async Task Flag_toggled_after_a_calculation_applies_on_the_next_one()
    {
        var seed = await SeedAsync("PIR");
        var repo = Repo();
        // قاعدة تصنيف: ربح 50٪ وحد 15٪، واستثناء الموظف 20٪ على بند الإيراد.
        await repo.SaveCategoryRuleAsync(new PayrollCommissionCategoryRule
        {
            CategoryId = seed.CategoryId, Method = PayrollCommissionMethods.Revenue,
            ProfitPercent = 50m, EmployeePercent = 0m, MaxPercentOfRevenue = 15m,
            IsActive = true, EffectiveFrom = ExecutionDate
        }, null);
        await repo.SaveCategoryExceptionAsync(new PayrollCommissionEmployeeCategoryException
        {
            EmployeeId = seed.EmployeeId, CategoryId = seed.CategoryId,
            EmployeePercent = 20m, PayrollItemId = seed.RevenueItemId, IsActive = true
        }, null);
        await ExecutionAsync(seed, "PIR-ITEM", ExecutionDate, 1800m);
        var runId = await RunAsync(ExecutionDate, ExecutionDate.AddMonths(1).AddDays(-1));

        // قبل ضبط العلم: 1800 × 50٪ × 20٪ = 180 (السلوك القديم كما هو).
        var engine = new PayrollCommissionEngine(repo);
        var before = await engine.CalculateForRunAsync(runId, seed.EmployeeId,
            seed.BranchId, ExecutionDate, ExecutionDate.AddMonths(1).AddDays(-1));
        Assert.Equal(180m, before.Amount);

        // ضبط العلم على بند الإيراد: 1800 × 100٪ × 20٪ = 360 مقصوصة بحد 15٪ = 270.
        var configuration = new PayrollConfigurationRepository(_db.Factory);
        await configuration.UpdateItemCommissionIgnoreProfitAsync(seed.RevenueItemId, true);
        var after = await engine.CalculateForRunAsync(runId, seed.EmployeeId,
            seed.BranchId, ExecutionDate, ExecutionDate.AddMonths(1).AddDays(-1));
        Assert.Equal(270m, after.Amount);
        Assert.Equal(270m, after.AmountsByItem![seed.RevenueItemId]);
    }

    [Fact]
    public async Task Net_profit_column_employee_keeps_the_product_percent()
    {
        var seed = await SeedAsync("PIN");
        var repo = Repo();
        await repo.SaveCategoryRuleAsync(new PayrollCommissionCategoryRule
        {
            CategoryId = seed.CategoryId, Method = PayrollCommissionMethods.Revenue,
            ProfitPercent = 50m, EmployeePercent = 0m, MaxPercentOfRevenue = 25m,
            IsActive = true, EffectiveFrom = ExecutionDate
        }, null);
        await repo.SaveCategoryExceptionAsync(new PayrollCommissionEmployeeCategoryException
        {
            EmployeeId = seed.EmployeeId, CategoryId = seed.CategoryId,
            EmployeePercent = 50m, PayrollItemId = seed.ProfitItemId, IsActive = true
        }, null);
        await ExecutionAsync(seed, "PIN-ITEM", ExecutionDate, 1000m);
        var runId = await RunAsync(ExecutionDate, ExecutionDate.AddMonths(1).AddDays(-1));

        // بند صافي الربح بلا علم: 1000 × 50٪ × 50٪ = 250، والحد 25٪ = 250 فلا يغيّر.
        var result = await new PayrollCommissionEngine(repo).CalculateForRunAsync(runId,
            seed.EmployeeId, seed.BranchId, ExecutionDate, ExecutionDate.AddMonths(1).AddDays(-1));
        Assert.Equal(250m, result.Amount);
        Assert.Equal(250m, result.AmountsByItem![seed.ProfitItemId]);
    }
}
