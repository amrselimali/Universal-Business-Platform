using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

public sealed partial class TreasuryService
{
    /// <summary>
    /// فحص النقدية المتاحة من شاشة الشفتات، لكل فرع بشكل منفصل:
    /// أول المدة مرة واحدة ثم الحركات وآخر المدة هو الرصيد المتاح
    /// للصرف لكل خزينة داخل كل فرع، بنفس حساب حارس الخزينة بالحرف
    /// وعزله ومسوداته. بصلاحية منفصلة خاصة بالفحص تمنح لمن يفحص،
    /// ونطاق الفروع فروع المستخدم (المدير العام يرى كل الفروع، كل
    /// فرع وحده لا مجمعاً).
    /// </summary>
    public async Task<IReadOnlyList<BranchCashAvailability>> CheckCashAvailabilityAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
            ActionCodes.CheckCashAvailability, ct: ct);
        var branchIds = CashCheckBranchIds(actor);
        if (!actor.IsSuperAdmin && branchIds.Length == 0)
            return Array.Empty<BranchCashAvailability>();
        return await _treasury.CashAvailabilityAsync(branchIds, ct);
    }

    /// <summary>
    /// تفصيل رقم مضغوط من فحص النقدية المتاحة: مستنداته سطراً سطراً
    /// بنفس حساب حارس الخزينة، ومجموعها يقفل على الرقم المضغوط.
    /// بنفس صلاحية الفحص المنفصلة ونطاق فروعه، محمياً من الخادم:
    /// فرع خارج نطاق المستخدم ممنوع ولو عرف معرّفه.
    /// </summary>
    public async Task<CashAvailabilityDetail> CashAvailabilityDetailAsync(
        ActorContext actor, Guid branchId, Guid treasuryId, string componentKey,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
            ActionCodes.CheckCashAvailability, ct: ct);
        if (!actor.IsSuperAdmin && !CashCheckBranchIds(actor).Contains(branchId))
            throw new ForbiddenException();
        return await _treasury.CashAvailabilityDetailAsync(branchId, treasuryId,
                   componentKey, ct)
               ?? throw new ValidationAppException(
                   "treasury.cash_check.detail_stale");
    }

    /// <summary>نطاق فروع الفحص والتفصيل واحد: فروع المستخدم المصرح بها.</summary>
    private static Guid[] CashCheckBranchIds(ActorContext actor)
    {
        var branchIds = BranchScope.Resolve(actor, null).ToArray();
        // بلا فروع مصرح بها لا يعني كل الفروع لغير المدير العام.
        if (!actor.IsSuperAdmin && branchIds.Length == 0)
            branchIds = actor.CurrentBranchId is { } current
                ? new[] { current } : Array.Empty<Guid>();
        return branchIds;
    }
}
