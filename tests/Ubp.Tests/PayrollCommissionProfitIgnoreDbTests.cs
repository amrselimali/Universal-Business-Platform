using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0302 — قراءة وحفظ عمود البند المستهدف في استثناء الموظف على التصنيف،
/// وعلم «تجاهل نسبة ربح الصنف» على بند المرتبات (بلا مساس بأي حساب).
/// </summary>
public sealed class PayrollCommissionProfitIgnoreDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollCommissionProfitIgnoreDbTests(TestDb db) => _db = db;

    [Fact]
    public async Task Category_exception_target_and_profit_flag_round_trip()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("CPI", "فرع علم العمولة");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "CPI-1", NameAr = "موظف عمولة", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        await using var connection = await _db.Factory.OpenAsync();
        var categoryId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO item_categories (id, code, name_ar)
            VALUES (@id, 'CPI-CAT', 'تصنيف عمولة') RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var revenueItemId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'CPI_REV', 'عمولة إيراد', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7() });

        var repo = new PayrollCommissionRepository(_db.Factory);
        await repo.SaveCategoryExceptionAsync(new PayrollCommissionEmployeeCategoryException
        {
            EmployeeId = employeeId, CategoryId = categoryId, EmployeePercent = 15m,
            PayrollItemId = revenueItemId, IsActive = true
        }, actor.UserId);

        var saved = (await repo.ListCategoryExceptionsAsync())
            .Single(x => x.EmployeeId == employeeId && x.CategoryId == categoryId);
        Assert.Equal(revenueItemId, saved.PayrollItemId);
        Assert.Equal("CPI_REV", saved.PayrollItemCode);

        // العلم على بند المرتبات: قراءة/حفظ على عمود واحد بلا مساس بالحساب.
        var configuration = new PayrollConfigurationRepository(_db.Factory);
        Assert.DoesNotContain(revenueItemId, await repo.IgnoreProfitItemIdsAsync());
        await configuration.UpdateItemCommissionIgnoreProfitAsync(revenueItemId, true);
        Assert.Contains(revenueItemId, await repo.IgnoreProfitItemIdsAsync());
        var item = (await configuration.ListItemsAsync(false))
            .Single(x => x.Id == revenueItemId);
        Assert.True(item.CommissionIgnoreProfitPercent);
        Assert.Null(item.AccountId);
    }
}
