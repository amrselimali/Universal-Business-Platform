using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إصلاحات شاشة تسويات المرتبات: حذف الملغاة (ورفض حذف المعتمدة)، سطور
/// التدقيق بالمبلغ والسبب، واسم فرع الموظف في سجل التسويات.
/// </summary>
public sealed class PayrollAdjustmentScreenFixesDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollAdjustmentScreenFixesDbTests(TestDb db) => _db = db;

    private PayrollOperationsRepository Ops() => new(_db.Factory);

    private PayrollAdjustmentService Service() => new(Ops(),
        new EmployeeRepository(_db.Factory), new PayrollConfigurationRepository(_db.Factory),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache));

    private async Task<(Guid EmployeeId, string Code, string Name, Guid ItemId)> SeedAsync(
        string code)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync(code, $"فرع {code}");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = code + "-1", NameAr = $"موظف {code}", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        await using var connection = await _db.Factory.OpenAsync();
        var itemId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, @code, 'بدل ثابت', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7(), code = code + "_ALLOW" });
        return (employeeId, code + "-1", $"موظف {code}", itemId);
    }

    private async Task<Guid> DraftAsync(
        (Guid EmployeeId, string Code, string Name, Guid ItemId) seed, decimal amount)
    {
        var actor = await _db.AdminActorAsync();
        return await Service().CreateAsync(new PayrollAdjustment
        {
            Id = Guid.CreateVersion7(), EmployeeId = seed.EmployeeId,
            PayrollItemId = seed.ItemId, Amount = amount,
            EffectiveDate = new DateOnly(2026, 12, 10), Reason = "تسوية اختبار",
            EmployeeCode = seed.Code, EmployeeNameAr = seed.Name
        }, actor);
    }

    [Fact]
    public async Task Cancelled_adjustment_can_be_deleted_and_audit_survives()
    {
        var seed = await SeedAsync("ADJF1");
        var actor = await _db.AdminActorAsync();
        var service = Service();
        var id = await DraftAsync(seed, 20m);
        Assert.True(await service.ApproveAsync(id, actor));
        Assert.True(await service.CancelAsync(id, actor));

        Assert.True(await service.DeleteAsync(id, actor));
        Assert.Null(await Ops().GetAdjustmentAsync(id));

        // سطور التدقيق تبقى بعد الحذف وبالمبلغ والسبب للعرض في الشاشة.
        var audit = await service.AuditAsync(id, actor);
        Assert.Contains(audit, x => x.Action == PayrollAdjustmentAuditActions.Deleted
            && x.Amount == 20m && x.Reason == "تسوية اختبار");
        Assert.Contains(audit, x => x.Action == PayrollAdjustmentAuditActions.Cancelled);
        Assert.Contains(audit, x => x.Action == PayrollAdjustmentAuditActions.Approved);
        Assert.Contains(audit, x => x.Action == PayrollAdjustmentAuditActions.Created);
    }

    [Fact]
    public async Task Approved_adjustment_cannot_be_deleted_until_cancelled()
    {
        var seed = await SeedAsync("ADJF2");
        var actor = await _db.AdminActorAsync();
        var service = Service();
        var id = await DraftAsync(seed, 50m);
        Assert.True(await service.ApproveAsync(id, actor));

        var error = await Assert.ThrowsAsync<ValidationAppException>(
            () => service.DeleteAsync(id, actor));
        Assert.Equal("validation.payroll_adjustment_delete_draft_or_cancelled_only",
            error.Code);
        Assert.NotNull(await Ops().GetAdjustmentAsync(id));
    }

    [Fact]
    public async Task Register_rows_carry_the_employee_branch_name()
    {
        var seed = await SeedAsync("ADJF3");
        var id = await DraftAsync(seed, 75m);

        var rows = await Ops().ListAdjustmentsAsync(new PayrollAdjustmentFilter
        {
            EmployeeId = seed.EmployeeId
        });
        var row = Assert.Single(rows, x => x.Id == id);
        Assert.Equal("فرع ADJF3", row.EmployeeBranchName);
        Assert.Equal(seed.Code, row.EmployeeCode);
    }
}
