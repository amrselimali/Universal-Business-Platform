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
        bool Activated, IReadOnlySet<Guid> ItemIds)> ResolveCommissionAsync(
        IReadOnlyList<PayrollItem> items,
        IReadOnlyList<PayrollEmployeeItem> employeeItems, CancellationToken ct)
    {
        var settings = _commissions is null ? null : await _commissions.SettingsAsync(ct);
        var item = settings is { IsEnabled: true, PayrollItemId: { } itemId }
            ? items.FirstOrDefault(x => x.Id == itemId) : null;
        // (0300) تفعيل أي بند عمولة — العام أو مستهدف قاعدة — يكفي لدخول
        // عمولته؛ غير المفعل يبقى بتنبيهه عند الحقن كما كان.
        var itemIds = _commissions is null || item is null
            ? (IReadOnlySet<Guid>)new HashSet<Guid>()
            : await _commissions.ItemIdsAsync(ct);
        var activated = itemIds.Count > 0 && employeeItems.Any(x =>
            x.IsActive && itemIds.Contains(x.PayrollItemId));
        return (settings, item, activated, itemIds);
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
        decimal proratedGross, IReadOnlyList<PayrollItem> items,
        IReadOnlyList<PayrollEmployeeItem> employeeItems, CancellationToken ct)
    {
        if (_commissions is null || settings is null) return;
        if (commissionActivated && commissionItem is not null)
        {
            var commission = await _commissions.CalculateForRunAsync(run.Id, employee.Id,
                employee.BranchId, run.VariablesFrom, variablesTo, ct);
            // (0299) كل بند مستهدف يأخذ مبلغه: قواعد موجَّهة لبندها، وما لا
            // قاعدة موجَّهة له يبقى على بند الإعدادات كما كان تماماً.
            var targets = commission.AmountsByItem is { Count: > 0 } split
                ? split
                : new Dictionary<Guid, decimal> { [commissionItem.Id] = commission.Amount };
            foreach (var (targetId, targetAmount) in targets)
            {
                var target = items.FirstOrDefault(x => x.Id == targetId);
                if (target is null) continue;
                mergedInputs[target.Code] =
                    built.Values.GetValueOrDefault(target.Code) + targetAmount;
                var cell = employeeItems.FirstOrDefault(x => x.PayrollItemId == targetId);
                if (cell is not { IsActive: true })
                    await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                        "PAYROLL_COMMISSION_TARGET_NOT_ACTIVATED",
                        $"Employee {employee.Code}: commission {targetAmount:N2} targets " +
                        $"payroll item '{target.Code}' not activated in the employee " +
                        "file, so it does not appear in the run.", ct);
                else if (cell.Amount != 0)
                    await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                        "PAYROLL_COMMISSION_TARGET_HAS_VALUE",
                        $"Employee {employee.Code}: payroll item '{target.Code}' carries " +
                        $"cell value {cell.Amount:N2}; commission items take the engine " +
                        $"amount {targetAmount:N2} only, so the cell value is ignored " +
                        "in the run and in contract gross — set it to zero.", ct);
            }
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
            if (commission.OldHeldCount > 0)
                await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                    "PAYROLL_COMMISSION_OLD_HELD",
                    $"Employee {employee.Code}: {commission.OldHeldCount} held " +
                    $"commission(s) before the variables period " +
                    $"({commission.OldHeldAmount:N2}) are not in this run; " +
                    "see the held-before-period follow-up list in the " +
                    "commissions screen.", ct);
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
