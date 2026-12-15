using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// (0303) تعليم التسويات التي دخلت الحساب: بعد حفظ نتيجة الموظف تُعلَّم تسوياته
/// المعتمدة التي بندها مفعّل له فعلاً بـ calculated + رقم الدورة، فلا تدخل دورة
/// أخرى. تسوية بندها غير مفعّل تبقى معتمدة لتُحسب في دورة لاحقة بلا ضياع.
/// </summary>
public sealed partial class PayrollRunCalculationService
{
    private async Task MarkAppliedAdjustmentsAsync(PayrollRun run,
        IReadOnlyList<PayrollAdjustment> adjustments, PayrollManualBasis basis, CancellationToken ct)
    {
        var activated = basis.ActivatedItems.Select(x => x.Id).ToHashSet();
        var applied = adjustments
            .Where(x => PayrollAdjustmentStatuses.IsApproved(x.Status)
                        && x.PayrollItemId is { } itemId && activated.Contains(itemId))
            .Select(x => x.Id)
            .ToList();
        if (applied.Count == 0) return;
        await _operations.MarkAdjustmentsCalculatedAsync(applied, run.Id, ct);
    }
}
