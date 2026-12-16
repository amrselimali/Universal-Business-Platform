using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>حذف موظف بصلاحية حذف منفصلة: ينجح للجديد ويرفض المرتبط بسجلات.</summary>
public sealed class EmployeeDeleteTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public EmployeeDeleteTests(TestDb db) => _db = db;

    private async Task<Employee> CreateAsync(ActorContext actor, string name)
        => await _db.MasterData().SaveEmployeeAsync(actor, null, 0, new EmployeeInput
        {
            NameAr = name, IsServiceExecutor = true, Phone = "01000000201"
        });

    [Fact]
    public async Task Delete_removes_employee_and_its_payroll_profile()
    {
        var actor = await _db.AdminActorAsync();
        var employee = await CreateAsync(actor, "موظف للحذف");
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "INSERT INTO payroll_employee_profiles (employee_id, status) VALUES (@id, 'draft')",
                new { id = employee.Id });

        await _db.MasterData().DeleteEmployeeAsync(actor, employee.Id);

        Assert.Null(await _db.EmployeeRepo.GetAsync(employee.Id));
        await using var check = await _db.Factory.OpenAsync();
        Assert.Equal(0, await check.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM payroll_employee_profiles WHERE employee_id = @id",
            new { id = employee.Id }));
    }

    [Fact]
    public async Task Delete_requires_the_separate_delete_permission()
    {
        var actor = await _db.AdminActorAsync();
        var employee = await CreateAsync(actor, "موظف محمي");
        var branch = await _db.CreateBranchAsync("ED-B-1", "فرع الحذف");
        var userId = await _db.CreateUserAsync("ed-user", "Passw0rd!", new[] { branch });
        var limited = new ActorContext
        {
            UserId = userId, Username = "ed-user", Language = "ar", TraceId = "test"
        };

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.MasterData().DeleteEmployeeAsync(limited, employee.Id));
        Assert.NotNull(await _db.EmployeeRepo.GetAsync(employee.Id));
    }

    [Fact]
    public async Task Delete_employee_with_related_records_is_refused_and_kept()
    {
        var actor = await _db.AdminActorAsync();
        var employee = await CreateAsync(actor, "موظف له حضور");
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync(
                "INSERT INTO payroll_employee_profiles (employee_id, status) VALUES (@id, 'draft')",
                new { id = employee.Id });
            await connection.ExecuteAsync(
                "INSERT INTO attendance_daily (employee_id, work_date) VALUES (@id, CURRENT_DATE)",
                new { id = employee.Id });
        }

        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.MasterData().DeleteEmployeeAsync(actor, employee.Id));
        Assert.Equal("validation.employee_in_use", ex.Code);
        Assert.NotNull(await _db.EmployeeRepo.GetAsync(employee.Id));
        await using var check = await _db.Factory.OpenAsync();
        Assert.Equal(1, await check.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM payroll_employee_profiles WHERE employee_id = @id",
            new { id = employee.Id }));
    }
}
