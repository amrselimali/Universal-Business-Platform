using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

public sealed partial class TreasuryService
{
    /// <summary>
    /// فحص النقدية المتاحة من شاشة الشفتات، لكل فرع بشكل منفصل:
    /// أول المدة والحركات مفصلة والرصيد المتاح للصرف لكل خزينة داخل
    /// كل فرع، بنفس معادلة حارس الخزينة وعزله ومسوداته. بصلاحية
    /// منفصلة خاصة بالفحص تمنح لمن يفحص، ونطاق الفروع فروع المستخدم
    /// (المدير العام يرى كل الفروع، كل فرع وحده لا مجمعاً).
    /// </summary>
    public async Task<IReadOnlyList<BranchCashAvailability>> CheckCashAvailabilityAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
            ActionCodes.CheckCashAvailability, ct: ct);
        var branchIds = BranchScope.Resolve(actor, null).ToArray();
        // بلا فروع مصرح بها لا يعني كل الفروع لغير المدير العام.
        if (!actor.IsSuperAdmin && branchIds.Length == 0)
            branchIds = actor.CurrentBranchId is { } current
                ? new[] { current } : Array.Empty<Guid>();
        if (!actor.IsSuperAdmin && branchIds.Length == 0)
            return Array.Empty<BranchCashAvailability>();
        return await _treasury.CashAvailabilityAsync(branchIds, ct);
    }
}
