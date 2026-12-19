using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تحويل خدمات/جلسات بين العملاء كنقل رصيد مدفوع: المسودة تنقل الكمية والرصيد،
/// والترحيل يُنشئ قيد دفعات العملاء المقدمة بين العميلين — 0315.
/// </summary>
public sealed class ServiceTransferService
{
    private readonly IServiceTransferRepository _repo;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public ServiceTransferService(IServiceTransferRepository repo, PermissionService permissions,
        AuditService audit)
    {
        _repo = repo; _permissions = permissions; _audit = audit;
    }

    /// <summary>الخدمات المتبقية القابلة للتحويل للعميل المحوَّل منه.</summary>
    public async Task<IReadOnlyList<TransferableServiceRow>> ListAvailableAsync(ActorContext actor,
        Guid branchId, Guid customerId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal, ActionCodes.TransferService,
            ct: ct);
        BranchScope.Ensure(actor, branchId);
        return await _repo.ListAvailableAsync(branchId, customerId, ct);
    }

    public async Task<ServiceTransfer> CreateAsync(ActorContext actor, ServiceTransferInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal, ActionCodes.TransferService,
            ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        var transfer = await _repo.CreateAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "service_transfers", transfer.Id.ToString(), "INSERT", null,
            new
            {
                transfer.DocNo, input.FromCustomerId, input.ToCustomerId,
                transfer.TotalQuantity, transfer.TotalAmount
            }, ct);
        // يبقى التحويل مسودةً ظاهرةً في الشفت وكشوف الحسابات كحركة معلّقة، ويُعتمد ويُرحَّل
        // عند مراجعة الشفت (مع إمكانية تعديل الكمية قبل الترحيل).
        return transfer;
    }

    public async Task<IReadOnlyList<ServiceTransfer>> ListAsync(ActorContext actor, Guid branchId,
        int limit = 100, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal, ActionCodes.View, ct: ct);
        BranchScope.Ensure(actor, branchId);
        return await _repo.ListAsync(branchId, limit, ct);
    }

    public async Task<ServiceTransfer> GetAsync(ActorContext actor, Guid transferId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal, ActionCodes.View, ct: ct);
        var transfer = await _repo.GetAsync(transferId, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, transfer.BranchId);
        return transfer;
    }

    /// <summary>ترحيل التحويل وإنشاء قيد نقل دفعات العملاء المقدمة.</summary>
    public async Task<ServiceTransfer> PostAsync(ActorContext actor, Guid transferId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Approve,
            ct: ct);
        var transfer = await _repo.GetAsync(transferId, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, transfer.BranchId);
        var posted = await _repo.PostAsync(transferId, actor.UserId, ct);
        await _audit.WriteAsync(actor, "service_transfers", transferId.ToString(), "UPDATE",
            new { status = ServiceTransferStatuses.Draft },
            new { status = posted.Status, posted.JournalEntryId }, ct);
        return posted;
    }
    public async Task<IReadOnlyList<ServiceTransferRepairRow>> PreviewRepairAsync(
        ActorContext actor, Guid? branchId = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements,
            ActionCodes.RepairServiceTransfers, ct: ct);
        var (branchIds, allBranches) = RepairBranchScope(actor, branchId);
        return await _repo.PreviewRepairAsync(branchIds, allBranches, ct);
    }

    public async Task<ServiceTransferRepairResult> ApplyRepairAsync(ActorContext actor,
        Guid? branchId, IReadOnlyCollection<Guid> transferIds,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements,
            ActionCodes.RepairServiceTransfers, ct: ct);
        var (branchIds, allBranches) = RepairBranchScope(actor, branchId);
        var result = await _repo.ApplyRepairAsync(branchIds, allBranches, transferIds,
            actor.UserId, ct);
        await _audit.WriteAsync(actor, "service_transfers",
            branchId?.ToString() ?? "all_authorized_branches", "UPDATE",
            null, new { result.RepairedTransfers, result.RepairedAmount, transferIds }, ct);
        return result;
    }

    public async Task<IReadOnlyList<ServiceTransferRepairRow>> ListPostedForReversalAsync(
        ActorContext actor, Guid? branchId = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements,
            ActionCodes.RepairServiceTransfers, ct: ct);
        var (branchIds, allBranches) = RepairBranchScope(actor, branchId);
        return await _repo.ListPostedForReversalAsync(branchIds, allBranches, ct);
    }

    private static (IReadOnlyCollection<Guid> BranchIds, bool AllBranches) RepairBranchScope(
        ActorContext actor, Guid? branchId)
    {
        if (branchId is { } id && id != Guid.Empty)
        {
            BranchScope.Ensure(actor, id);
            return (new[] { id }, false);
        }
        if (actor.IsSuperAdmin) return (Array.Empty<Guid>(), true);
        var entitled = actor.AllBranchIds.Count > 0
            ? actor.AllBranchIds : actor.AllowedBranchIds;
        return (entitled.Distinct().ToArray(), false);
    }

    public async Task<ServiceTransfer> ReverseAsync(ActorContext actor, Guid transferId,
        string? reason, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements,
            ActionCodes.RepairServiceTransfers, ct: ct);
        var transfer = await _repo.GetAsync(transferId, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, transfer.BranchId);
        var reversed = await _repo.ReverseAsync(transferId, reason, actor.UserId, ct);
        await _audit.WriteAsync(actor, "service_transfers", transferId.ToString(), "UPDATE",
            new { status = transfer.Status },
            new { status = reversed.Status, reason }, ct);
        return reversed;
    }
}
