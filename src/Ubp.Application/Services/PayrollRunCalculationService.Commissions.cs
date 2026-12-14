using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء عمولات التنفيذ وأجر الجلسة من PayrollRunCalculationService (0287).</summary>
public sealed partial class PayrollRunCalculationService
{
    /// <summary>
    /// إعدادات العمولات وبندها وحالة تفعيله للموظف: بلا محرك أو بلا تفعيل
    /// أو بلا بند مختار/مفعَّل للموظف لا يدخل المحرك الحساب إطلاقاً.
    /// </summary>
    private async Task<(PayrollCommissionSettings? Settings, PayrollItem? Item,
        bool Activated)> ResolveCommissionAsync(IReadOnlyList<PayrollItem> items,
        IReadOnlyList<PayrollEmployeeItem> employeeItems, CancellationToken ct)
    {
        var settings = _commissions is null ? null : await _commissions.SettingsAsync(ct);
        var item = settings is { IsEnabled: true, PayrollItemId: { } itemId }
            ? items.FirstOrDefault(x => x.Id == itemId) : null;
        var activated = item is not null && employeeItems.Any(x =>
            x.PayrollItemId == item.Id && x.IsActive);
        return (settings, item, activated);
    }

    /// <summary>
    /// حقن عمولة المحرك في مدخلات الدورة وحارس أجر الجلسة: مبلغ المحرك
    /// يدخل بند العمولة فوق تسوياته اليدوية ويُنشر COMMISSION_TOTAL
    /// للمعادلات، ووضع zero_when_commission يصفّر EXECUTION_TOTAL لمنع
    /// ازدواج مزوّد التنفيذ، والمعلّقات تظهر ملاحظات في الدورة.
    /// </summary>
    private async Task ApplyCommissionsAsync(PayrollRun run, Employee employee,
        PayrollCommissionSettings? settings, PayrollItem? commissionItem,
        bool commissionActivated, PayrollCalculationInputs built,
        Dictionary<string, decimal> mergedInputs, DateOnly variablesTo,
        decimal proratedGross, CancellationToken ct)
    {
        if (_commissions is null || settings is null) return;
        if (commissionActivated && commissionItem is not null)
        {
            var commission = await _commissions.CalculateForRunAsync(run.Id, employee.Id,
                employee.BranchId, run.VariablesFrom, variablesTo, ct);
            mergedInputs[commissionItem.Code] =
                built.Values.GetValueOrDefault(commissionItem.Code) + commission.Amount;
            mergedInputs["COMMISSION_TOTAL"] = commission.Amount;
            if (string.Equals(settings.ExecutionProviderMode,
                    PayrollCommissionProviderModes.ZeroWhenCommission,
                    StringComparison.OrdinalIgnoreCase))
                mergedInputs[PayrollProviderCatalog.Execution.VariableName] = 0m;
            if (commission.HeldUnlistedCount > 0)
                await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                    "PAYROLL_COMMISSION_HELD_UNLISTED",
                    $"Employee {employee.Code}: {commission.HeldUnlistedCount} executed " +
                    $"line(s) held, item not in commission rules " +
                    $"(revenue {commission.HeldUnlistedRevenue:N2}); list the item or " +
                    "exclude it in the commissions screen.", ct);
            if (commission.HeldUncollectedCount > 0)
                await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                    "PAYROLL_COMMISSION_HELD_UNCOLLECTED",
                    $"Employee {employee.Code}: {commission.HeldUncollectedCount} " +
                    $"commission line(s) held until collection " +
                    $"({commission.HeldUncollectedAmount:N2}).", ct);
        }

        // حارس أجر الجلسة: أجر جلسة في فترة المتغيرات مع مرتب مفعَّل
        // (إجمالي عقد موجب) ملاحظة تنبيه/مانعة حسب إعداد الشاشة.
        var guardMode = PayrollSessionFeeGuardModes.Normalize(settings.SessionFeeGuardMode);
        if (guardMode == PayrollSessionFeeGuardModes.Off || proratedGross <= 0) return;
        var sessionFees = await _commissions.SessionFeeTotalAsync(employee.Id,
            run.VariablesFrom, variablesTo, ct);
        if (sessionFees > 0)
            await AddIssueAsync(run.Id,
                guardMode == PayrollSessionFeeGuardModes.Blocking
                    ? PayrollIssueSeverities.Blocking : PayrollIssueSeverities.Warning,
                "PAYROLL_SESSION_FEE_WITH_SALARY",
                $"Employee {employee.Code}: session fees {sessionFees:N2} in the " +
                "variables period while a salary is activated; check for " +
                "double payment.", ct);
    }
}
