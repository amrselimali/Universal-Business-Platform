using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// شاشة سلف وقروض الموظفين: فلترة السلف والعرض بالمتبقي، التسويات (نقدًا/حساب/مرتب)،
/// خطة التقسيط، والتسجيلات الجديدة على الحسابات المربوطة بالموظفين — 0226.
/// </summary>
public sealed partial class EmployeeAdvanceService
{
    /// <summary>قائمة السلف مع المسدد والمتبقي والأقساط وحالة التسوية.</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceRow>> ListDetailedAsync(ActorContext actor,
        EmployeeAdvanceFilter filter, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        EnsureScope(actor, filter.BranchId);
        return await _repo.ListDetailedAsync(filter, ct);
    }

    /// <summary>التسجيلات الجديدة على الحسابات المربوطة بالموظفين (علاجية/سلف) غير المسوّاة.</summary>
    public async Task<IReadOnlyList<EmployeeAdvancePosting>> ListLinkedPostingsAsync(
        ActorContext actor, EmployeeAdvanceFilter filter, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        EnsureScope(actor, filter.BranchId);
        return await _repo.ListLinkedPostingsAsync(filter, ct);
    }

    /// <summary>حركات تسوية سلفة.</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceMovement>> MovementsAsync(ActorContext actor,
        Guid advanceId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        return await _repo.ListMovementsAsync(advanceId, ct);
    }

    /// <summary>خطة أقساط السلفة.</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceInstallment>> InstallmentsAsync(
        ActorContext actor, Guid advanceId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        return await _repo.ListInstallmentsAsync(advanceId, ct);
    }

    /// <summary>صرف سلفة جديدة من شاشة السلف (بدون اشتراط صلاحية شاشة المصروفات).</summary>
    public async Task<EmployeeAdvance> CreateFromLoansAsync(ActorContext actor,
        EmployeeAdvanceInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        var advance = await _repo.CreateAndPostAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advances", advance.Id.ToString(), "INSERT", null,
            new { advance.DocNo, advance.EmployeeId, advance.Amount, advance.ChargeAccountId }, ct);
        return advance;
    }

    /// <summary>تسوية سلفة/تسجيل موظف: نقدًا من الخزينة أو على حساب محدد أو ضمن المرتب.</summary>
    public async Task<EmployeeAdvanceSettlement> SettleAsync(ActorContext actor,
        EmployeeAdvanceSettlementInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        var settlement = await _repo.SettleAsync(input, actor.UserId, ct);
        BranchScope.Ensure(actor, settlement.BranchId);
        await _audit.WriteAsync(actor, "employee_advance_settlements", settlement.Id.ToString(),
            "INSERT", null, new
            {
                settlement.DocNo, settlement.AdvanceId, settlement.SourceLineId,
                settlement.EmployeeId, settlement.Amount, settlement.Method
            }, ct);
        return settlement;
    }

    /// <summary>إنشاء خطة تقسيط للسلفة (أقساط شهرية/دورية).</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceInstallment>> CreatePlanAsync(
        ActorContext actor, EmployeeAdvancePlanInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        var plan = await _repo.CreatePlanAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advance_installments", input.AdvanceId.ToString(),
            "INSERT", null, new { input.AdvanceId, input.Count, input.EveryMonths, Total = plan.Sum(p => p.Amount) }, ct);
        return plan;
    }

    /// <summary>إنشاء خطة تقسيط لجزاء (أقساط شهرية/دورية) — الإصلاح 1.</summary>
    public async Task<IReadOnlyList<EmployeePenaltyInstallment>> CreatePenaltyPlanAsync(
        ActorContext actor, PenaltyPlanInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        var plan = await _repo.CreatePenaltyPlanAsync(input, actor.UserId, ct);
        var penaltyId = plan.FirstOrDefault()?.PenaltyId ?? input.PenaltyId;
        await _audit.WriteAsync(actor, "employee_penalty_installments", penaltyId.ToString(),
            "INSERT", null, new { PenaltyId = penaltyId, input.Count, input.EveryMonths, Total = plan.Sum(p => p.Amount) }, ct);
        return plan;
    }

    /// <summary>الحسابات المربوطة بالشاشة (سلف/علاج) — 0227.</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceLinkedAccount>> LinkedAccountsAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        return await _repo.ListLinkedAccountsAsync(ct);
    }

    /// <summary>ربط حساب سلف/علاج بالشاشة (اختياريًا لموظف محدد) — 0227.</summary>
    public async Task<EmployeeAdvanceLinkedAccount> AddLinkedAccountAsync(ActorContext actor,
        EmployeeAdvanceLinkedAccountInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Edit, ct: ct);
        var linked = await _repo.AddLinkedAccountAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advance_linked_accounts", linked.Id.ToString(),
            "INSERT", null, new { linked.AccountId, linked.EmployeeId, linked.Kind }, ct);
        return linked;
    }

    /// <summary>فك ربط حساب من الشاشة — 0227.</summary>
    public async Task RemoveLinkedAccountAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Edit, ct: ct);
        await _repo.RemoveLinkedAccountAsync(id, ct);
        await _audit.WriteAsync(actor, "employee_advance_linked_accounts", id.ToString(), "DELETE",
            new { Id = id }, null, ct);
    }

    private static void EnsureScope(ActorContext actor, Guid? branchId)
    {
        if (branchId is { } selected && selected != Guid.Empty)
            BranchScope.Ensure(actor, selected);
    }
}
