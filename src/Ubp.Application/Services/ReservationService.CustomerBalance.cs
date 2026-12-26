using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

public sealed partial class ReservationService
{
    /// <summary>
    /// رصيد عميل من الخدمات في فرع الشفت المعروض تقريره — يُجلب عند الضغط على زر
    /// الرصيد في تقرير الشفت فقط، من السيرفر مباشرة بلا كاش. الصلاحية هي صلاحية
    /// عرض تقرير الشفت نفسها (لا صلاحية جديدة)، ونطاق الفرع محروس حتى لا يرى
    /// المستخدم رصيد فرع لا يحق له رؤيته.
    /// </summary>
    public async Task<CustomerServiceBalance> GetCustomerServiceBalanceAsync(
        ActorContext actor, Guid branchId, Guid customerId, CancellationToken ct = default)
    {
        var allowed = await _permissions.HasAsync(actor, ScreenCodes.TreasuryShifts,
                          ActionCodes.View, ct)
                      || await _permissions.HasAsync(actor, ScreenCodes.Reservations,
                          ActionCodes.View, ct);
        if (!allowed) throw new ForbiddenException();
        BranchScope.Ensure(actor, branchId);
        return await _reservations.GetCustomerServiceBalanceAsync(branchId, customerId, ct)
               ?? throw new NotFoundAppException();
    }
}
