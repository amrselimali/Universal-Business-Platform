using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

public sealed partial class TreasuryService
{
    /// <summary>معاينة تسوية شفت الدكتور الخارجي قبل الإقفال اليدوي.</summary>
    public async Task<ExternalDoctorSettlementPreview> GetExternalDoctorSettlementAsync(
        ActorContext actor, Guid shiftId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.View,
            ct: ct);
        var shift = await _treasury.GetShiftAsync(shiftId, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, shift.BranchId);
        return await _treasury.GetExternalDoctorSettlementAsync(shiftId, ct);
    }

    /// <summary>معاينة إصلاح تخصيص تسويات الدكتور الخارجي القديمة — 0321.</summary>
    public async Task<IReadOnlyList<ExternalDoctorSettlementRepairRow>>
        PreviewExternalDoctorSettlementRepairAsync(ActorContext actor, Guid? branchId,
            CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
            ActionCodes.RepairExternalDoctorSettlements, ct: ct);
        var (branchIds, allBranches) = DoctorRepairBranchScope(actor, branchId);
        return await _treasury.PreviewExternalDoctorSettlementRepairAsync(
            branchIds, allBranches, branchId, ct);
    }

    public async Task<ExternalDoctorSettlementRepairResult>
        ApplyExternalDoctorSettlementRepairAsync(ActorContext actor, Guid? branchId,
            IReadOnlyCollection<Guid> shiftIds, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
            ActionCodes.RepairExternalDoctorSettlements, ct: ct);
        var (branchIds, allBranches) = DoctorRepairBranchScope(actor, branchId);
        var result = await _treasury.ApplyExternalDoctorSettlementRepairAsync(
            branchIds, allBranches, branchId, shiftIds, actor.UserId, ct);
        await _audit.WriteAsync(actor, "cashier_shifts",
            branchId?.ToString() ?? "all_authorized_branches", "UPDATE", null,
            new { result.ShiftsApplied, result.AllocatedAmount, result.Exceptions,
                  shiftIds }, ct);
        return result;
    }

    private static (IReadOnlyCollection<Guid> BranchIds, bool AllBranches)
        DoctorRepairBranchScope(ActorContext actor, Guid? branchId)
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
}
