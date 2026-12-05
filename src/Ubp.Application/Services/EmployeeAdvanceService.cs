using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>صرف سلفة لموظف من المصروفات التشغيلية على حساب مختار — 0084.</summary>
public sealed partial class EmployeeAdvanceService
{
    private readonly IEmployeeAdvanceRepository _repo;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public EmployeeAdvanceService(IEmployeeAdvanceRepository repo, PermissionService permissions,
        AuditService audit)
    {
        _repo = repo; _permissions = permissions; _audit = audit;
    }

    /// <summary>
    /// طلب سلفة جديد من المصروفات التشغيلية (مسودة — البند 8): يُنشأ الطلب
    /// بلا قيد، ويُعتمد ويُصرف لاحقاً من شاشة السلف عبر
    /// <c>ApproveAndDisburseAsync</c> — إلا إن كان وضع الاعتماد في السياسة
    /// 'immediate' (البند (أ)) فيُعتمد ويُصرف فوراً في نفس الخطوة.
    /// </summary>
    public async Task<EmployeeAdvance> CreateAsync(ActorContext actor, EmployeeAdvanceInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Create,
            ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        return await CreateDraftAndMaybeDisburseAsync(actor, input, ct);
    }

    public async Task<IReadOnlyList<EmployeeAdvance>> ListAsync(ActorContext actor, Guid branchId,
        DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.View,
            ct: ct);
        BranchScope.Ensure(actor, branchId);
        return await _repo.ListAsync(branchId, from, to, 200, ct);
    }
}
