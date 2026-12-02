using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// مطابقة أرصدة الخزائن بين الشفت والأستاذ (مركز الترحيل والمطابقات): العرض والتحليل — 0228.
/// </summary>
public sealed partial class TreasuryService
{
    /// <summary>سطور المطابقة: رصيد الشفت (معدود/متوقع) مقابل رصيد الأستاذ لكل خزينة.</summary>
    public async Task<IReadOnlyList<ShiftGlReconciliationRow>> ListShiftGlReconciliationAsync(
        ActorContext actor, Guid? branchId, DateTime? to = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.View, ct: ct);
        return await _treasury.ListShiftGlReconciliationAsync(
            BranchScope.Effective(actor, branchId), to, ct);
    }

    /// <summary>تحليل فرق خزينة: مكوّناته والمستندات المسبِّبة له.</summary>
    public async Task<ShiftGlReconciliationDetail> GetShiftGlReconciliationDetailAsync(
        ActorContext actor, Guid treasuryId, Guid? branchId, DateTime? to = null,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.View, ct: ct);
        return await _treasury.GetShiftGlReconciliationDetailAsync(treasuryId,
            BranchScope.Effective(actor, branchId), to, ct) ?? throw new NotFoundAppException();
    }
}
