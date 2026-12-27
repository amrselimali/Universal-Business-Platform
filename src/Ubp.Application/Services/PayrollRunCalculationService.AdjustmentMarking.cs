using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// تعليم التسويات التي دخلت الحساب فعلاً: بعد حفظ نتيجة الموظف تُعلَّم تسوياته
/// المعتمدة بـ calculated + رقم الدورة فقط إن دخلت مبلغ بندها في سطور النتيجة
/// (AdjustmentApplied غير صفر، أو تسويات البند متعادلة المجموع فدخلت وتصافرت).
/// تسوية بندها غير مفعّل للموظف، أو مرتب موقوف بلا سطور، أو ابتلعت حدود البند
/// تسويته كلها، تبقى معتمدة وتدخل أول دورة تقدر تؤثر فيها — لا ضياع صامت.
/// </summary>
public sealed partial class PayrollRunCalculationService
{
    private async Task MarkAppliedAdjustmentsAsync(PayrollRun run,
        IReadOnlyList<PayrollAdjustment> adjustments, PayrollManualBasis basis,
        PayrollCalculationBreakdown breakdown, CancellationToken ct)
    {
        var codeByItemId = basis.ActivatedItems.ToDictionary(x => x.Id, x => x.Code);
        var appliedByCode = breakdown.Lines
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.AdjustmentApplied),
                StringComparer.OrdinalIgnoreCase);
        var sumByItemId = adjustments
            .Where(x => x.PayrollItemId is not null)
            .GroupBy(x => x.PayrollItemId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));
        var applied = adjustments
            .Where(x => PayrollAdjustmentStatuses.IsApproved(x.Status)
                        && x.PayrollItemId is { } itemId
                        && codeByItemId.TryGetValue(itemId, out var code)
                        && appliedByCode.TryGetValue(code, out var entered)
                        && (entered != 0m || sumByItemId.GetValueOrDefault(itemId) == 0m))
            .Select(x => x.Id)
            .ToList();
        if (applied.Count == 0) return;
        await _operations.MarkAdjustmentsCalculatedAsync(applied, run.Id, ct);
    }
}
