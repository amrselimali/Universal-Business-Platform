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

    /// <summary>
    /// تاب «تنبيهاتي»: دورة بفرعين (فرعها وفرع موظف فيها) ترى تنبيه
    /// الشركة وتنبيهي الفرعين بالترتيب، ولا ترى فرعاً خارجها ولا
    /// المعطّل؛ وبعد تعطيل تنبيه وإعادة القراءة كما عند إعادة
    /// الاحتساب يختفي وحده.
    /// </summary>
    [Fact]
    public async Task Run_alerts_cover_run_branches_only()
    {
        var actor = await _db.AdminActorAsync();
        var service = Service();
        await using var connection = await _db.Factory.OpenAsync();
        var branches = (await connection.QueryAsync<Guid>(
            "SELECT id FROM branches ORDER BY code LIMIT 3")).ToList();
        while (branches.Count < 3)
            branches.Add(await connection.ExecuteScalarAsync<Guid>(
                "INSERT INTO branches (code, name_ar) VALUES " +
                $"('ALERT-{branches.Count}', 'فرع تنبيهات') RETURNING id"));
        var (branchA, branchB, branchC) = (branches[0], branches[1], branches[2]);

        var companyId = await service.SaveAsync(new PayrollCalculationAlert
        { Message = "شركة الدورة", IsEnabled = true, SortOrder = 3 }, actor);
        var aId = await service.SaveAsync(new PayrollCalculationAlert
        { Message = "فرع الدورة", BranchId = branchA, IsEnabled = true, SortOrder = 1 }, actor);
        var bId = await service.SaveAsync(new PayrollCalculationAlert
        { Message = "فرع موظف الدورة", BranchId = branchB, IsEnabled = true, SortOrder = 2 }, actor);
        await service.SaveAsync(new PayrollCalculationAlert
        { Message = "فرع خارج الدورة", BranchId = branchC, IsEnabled = true, SortOrder = 0 }, actor);
        await service.SaveAsync(new PayrollCalculationAlert
        { Message = "معطّل الدورة", BranchId = branchA, IsEnabled = false, SortOrder = 0 }, actor);

        var runId = Guid.CreateVersion7();
        var employeeId = Guid.CreateVersion7();
        var day = new DateOnly(2026, 12, 1);
        await connection.ExecuteAsync(
            "INSERT INTO employees (id, code, name_ar) " +
            "VALUES (@employeeId, 'ALERT-E-1', 'موظف تنبيهات')",
            new { employeeId });
        await connection.ExecuteAsync("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from,
                salary_to, variables_from, variables_to)
            VALUES (@runId, 'calculated', @branchA, @day, @day, @day, @day)
            """, new { runId, branchA, day });
        await connection.ExecuteAsync("""
            INSERT INTO payroll_run_employees (run_id, employee_id, branch_id)
            VALUES (@runId, @employeeId, @branchB)
            """, new { runId, employeeId, branchB });

        var shown = await service.ListEnabledForRunAsync(runId);
        Assert.Equal(new[] { aId, bId, companyId },
            shown.Select(a => a.Id).ToArray());

        // تعطيل ثم إعادة قراءة (إعادة احتساب): يختفي المعطّل وحده.
        var bAlert = (await service.ListAsync()).Single(a => a.Id == bId);
        bAlert.IsEnabled = false;
        await service.SaveAsync(bAlert, actor);
        var afterRecalc = await service.ListEnabledForRunAsync(runId);
        Assert.Equal(new[] { aId, companyId },
            afterRecalc.Select(a => a.Id).ToArray());
    }
}
