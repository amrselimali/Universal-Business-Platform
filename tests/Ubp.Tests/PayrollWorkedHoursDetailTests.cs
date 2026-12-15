using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>تفصيل بند ساعات العمل: سطر لكل يوم بمواعيده وساعاته وسعر الساعة.</summary>
public sealed class PayrollWorkedHoursDetailTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollWorkedHoursDetailTests(TestDb db) => _db = db;

    [Fact]
    public async Task Worked_hours_detail_lists_each_day_and_sums_to_amount()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("AD-WH", "فرع ساعات العمل");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "AD-WH-1", NameAr = "موظفة ساعات العمل", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        await using var connection = await _db.Factory.OpenAsync();
        // أساس 7440 ÷ 31 يوم ÷ 8 ساعات = 30 للساعة.
        var basicId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'AD_WH_BASIC', 'راتب أساسي', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7() });
        await connection.ExecuteAsync("""
            INSERT INTO payroll_employee_items (id, employee_id, payroll_item_id,
                is_active, amount)
            VALUES (@id, @employee, @item, true, 7440)
            """, new { id = Guid.CreateVersion7(), employee = employeeId, item = basicId });
        await connection.ExecuteAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'AD_WH_HOURS', 'ساعات العمل', 'earning')
            """, new { id = Guid.CreateVersion7() });
        var runId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'calculated', @branch, '2026-12-01', '2026-12-31',
                '2026-11-24', '2026-12-23') RETURNING id
            """, new { id = Guid.CreateVersion7(), branch });
        await connection.ExecuteAsync("""
            INSERT INTO attendance_daily (id, employee_id, work_date, worked_hours,
                overtime_hours, absence_hours, check_in, check_out, status)
            VALUES (@id1, @employee, '2026-12-02', 8, 0, 0, '10:00', '18:00', 'approved'),
                   (@id2, @employee, '2026-12-03', 6, 0, 0, '10:00', '16:00', 'approved')
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
            employee = employeeId
        });

        var service = new PayrollAmountDetailService(
            _db.Factory, new PayrollConfigurationRepository(_db.Factory));
        var lines = await service.ListSourceLinesAsync(
            runId, employeeId, "AD_WH_HOURS", 420m);

        Assert.Equal(3, lines.Count); // سعر الساعة + يومان
        Assert.Equal(420m, lines.Where(l => !l.IsInfo).Sum(l => l.Amount));
        Assert.Contains("دخول 10:00", lines[1].InfoAr);
        Assert.Contains("خروج 18:00", lines[1].InfoAr);
        Assert.Contains("ساعات اليوم 8", lines[1].InfoAr);
        Assert.Contains("سعر الساعة", lines[1].InfoAr);
    }
}
