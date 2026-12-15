using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// (0303) إلغاء دورة بعد حسابها: تسوياتها التي حسبتها ترجع «مسودة» وتُفرَّغ حقول
/// الحساب، فتُعاد مراجعتها واعتمادها من جديد ولا تبقى معلّقة على دورة ملغاة.
/// تسويات أي دورة أخرى لا تُلمس.
/// </summary>
public sealed partial class PayrollRunService
{
    private IPayrollOperationsRepository? _operations;
    private IPayrollOperationsRepository Operations =>
        _operations ??= new PayrollOperationsRepository(_factory);

    private async Task ReleaseRunAdjustmentsAsync(string status, Guid runId, ActorContext? actor,
        CancellationToken ct)
    {
        if (!string.Equals(status, PayrollRunStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            return;
        var actorName = string.IsNullOrWhiteSpace(actor?.Name) ? actor?.Username : actor!.Name;
        await Operations.ReleaseAdjustmentsFromRunAsync(runId, actor?.UserId, actorName, ct);
    }
}
