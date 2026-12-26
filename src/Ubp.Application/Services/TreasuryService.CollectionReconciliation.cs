using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// مطابقة «الإيراد النقدي × تحصيلات الشفتات» في مركز الترحيل والمطابقات،
/// بنفس صلاحية الشاشة ونطاق فروع المستخدم.
/// </summary>
public sealed partial class TreasuryService
{
    public async Task<CollectionReconciliation?> GetCollectionReconciliationAsync(
        ActorContext actor, Guid? branchId, DateTime from, DateTime to,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter,
            ActionCodes.View, ct: ct);
        // الإيراد النقدي معرّف لفرع واحد؛ بلا فرع لا مطابقة.
        if (BranchScope.Effective(actor, branchId) is not { } effective)
            return null;
        return await _treasury.GetCollectionReconciliationAsync(effective,
            from, to, ct);
    }
}
