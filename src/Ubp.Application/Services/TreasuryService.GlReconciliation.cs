using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// مطابقة أرصدة الخزائن بين الشفت والأستاذ (مركز الترحيل والمطابقات): العرض والتحليل — 0228.
/// </summary>
public sealed partial class TreasuryService
{
    /// <summary>سطور المطابقة: رصيد الشفت (معدود/متوقع) مقابل رصيد الأستاذ خلال الفترة.</summary>
    public async Task<IReadOnlyList<ShiftGlReconciliationRow>> ListShiftGlReconciliationAsync(
        ActorContext actor, Guid? branchId, DateTime? from = null, DateTime? to = null,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.View, ct: ct);
        return await _treasury.ListShiftGlReconciliationAsync(
            BranchScope.Effective(actor, branchId), from, to, ct);
    }

    /// <summary>تحليل فرق خزينة **خلال الفترة**: شفتات الفترة + قيود الأستاذ داخلها.</summary>
    public async Task<ShiftGlReconciliationDetail> GetShiftGlReconciliationDetailAsync(
        ActorContext actor, Guid treasuryId, Guid? branchId, DateTime? from = null,
        DateTime? to = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.View, ct: ct);
        return await _treasury.GetShiftGlReconciliationDetailAsync(treasuryId,
            BranchScope.Effective(actor, branchId), from, to, ct)
            ?? throw new NotFoundAppException();
    }

    /// <summary>متابعة عدادات الأجهزة (أصول ثابتة لها عداد) — بدون فرع = كل الفروع.</summary>
    public async Task<IReadOnlyList<AssetMeterMonitorRow>> ListAssetMetersAsync(
        ActorContext actor, Guid? branchId, DateTime from, DateTime to,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.View, ct: ct);
        // بدون فلتر: السوبر أدمن يرى كل الفروع، وغيره نطاقه الفعلي.
        return await _treasury.ListAssetMetersAsync(BranchScope.Effective(actor, branchId),
            from, to, ct);
    }

    /// <summary>تحليل فرق عدّاد جهاز بالأيام (سبب الفرق).</summary>
    public async Task<AssetMeterDetail> GetAssetMeterDetailAsync(ActorContext actor,
        Guid assetId, Guid? branchId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.View, ct: ct);
        return await _treasury.GetAssetMeterDetailAsync(assetId,
            BranchScope.Effective(actor, branchId), from, to, ct) ?? throw new NotFoundAppException();
    }
}
