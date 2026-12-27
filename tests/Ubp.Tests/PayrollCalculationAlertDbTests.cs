using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تنبيهات احتساب المرتبات النصية (0364): إضافة وتعديل وتفعيل وتعطيل
/// وحذف من إعداد المرتبات، وتنبيه الشركة كلها يظهر لأي فروع دورة
/// وتنبيه الفرع فقط لو فرعه ضمن فروعها، والمعطّل لا يظهر أبداً.
/// </summary>
public sealed class PayrollCalculationAlertDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollCalculationAlertDbTests(TestDb db) => _db = db;

    private PayrollCalculationAlertService Service() => new(
        new PayrollCalculationAlertRepository(_db.Factory),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))));

    [Fact]
    public async Task Alerts_crud_and_branch_visibility()
    {
        var actor = await _db.AdminActorAsync();
        var service = Service();

        await using var connection = await _db.Factory.OpenAsync();
        var branches = (await connection.QueryAsync<Guid>(
            "SELECT id FROM branches ORDER BY code LIMIT 2")).ToList();
        if (branches.Count < 2)
            branches.Add(await connection.ExecuteScalarAsync<Guid>(
                "INSERT INTO branches (code, name_ar) " +
                "VALUES ('ALERT-B', 'فرع التنبيهات') RETURNING id"));
        var (branchA, branchB) = (branches[0], branches[1]);

        var companyId = await service.SaveAsync(new PayrollCalculationAlert
        {
            Message = "تنبيه الشركة", BranchId = null,
            IsEnabled = true, SortOrder = 2
        }, actor);
        var branchId = await service.SaveAsync(new PayrollCalculationAlert
        {
            Message = "تنبيه الفرع", BranchId = branchA,
            IsEnabled = true, SortOrder = 1
        }, actor);
        var disabledId = await service.SaveAsync(new PayrollCalculationAlert
        {
            Message = "تنبيه معطّل", BranchId = branchA,
            IsEnabled = false, SortOrder = 0
        }, actor);

        // دورة بفرع التنبيه: الفرع أولاً بالترتيب ثم الشركة، والمعطّل غائب.
        var forA = await service.ListEnabledForBranchesAsync(new[] { branchA });
        Assert.Equal(new[] { branchId, companyId },
            forA.Select(a => a.Id).ToArray());

        // دورة بفرع آخر: تنبيه الشركة وحده.
        var forB = await service.ListEnabledForBranchesAsync(new[] { branchB });
        Assert.Equal(new[] { companyId }, forB.Select(a => a.Id).ToArray());

        // تعديل النص وتعطيل تنبيه الفرع يخرجه من الظهور.
        var branchAlert = (await service.ListAsync())
            .Single(a => a.Id == branchId);
        branchAlert.Message = "تنبيه الفرع المعدّل";
        branchAlert.IsEnabled = false;
        await service.SaveAsync(branchAlert, actor);
        var afterDisable =
            await service.ListEnabledForBranchesAsync(new[] { branchA });
        Assert.Equal(new[] { companyId },
            afterDisable.Select(a => a.Id).ToArray());
        Assert.Equal("تنبيه الفرع المعدّل", (await service.ListAsync())
            .Single(a => a.Id == branchId).Message);

        // نص فارغ مرفوض، والحذف يزيل التنبيه من الإدارة.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            service.SaveAsync(new PayrollCalculationAlert { Message = "  " },
                actor));
        await service.DeleteAsync(disabledId, actor);
        Assert.DoesNotContain(await service.ListAsync(),
            a => a.Id == disabledId);
    }
}
