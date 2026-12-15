using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء معاينة عمولات التنفيذ من PayrollNetCalculationService (0287).</summary>
public sealed partial class PayrollNetCalculationService
{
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

    /// <summary>معاينة عمولة المحرك بلا كتابة دفتر، مع منع ازدواج المزوّد نفسه.</summary>
    private async Task ApplyCommissionPreviewAsync(Employee employee,
        PayrollCommissionSettings? settings, PayrollItem? commissionItem,
        bool commissionActivated, PayrollCalculationInputs built,
        Dictionary<string, decimal> inputs, DateOnly from, DateOnly to,
        IReadOnlyList<PayrollItem> items, CancellationToken ct)
    {
        if (_commissions is null || settings is null
            || !commissionActivated || commissionItem is null) return;
        var byItem = await _commissions.PreviewByItemAsync(employee.Id,
            employee.BranchId, from, to, ct);
        foreach (var (targetId, targetAmount) in byItem)
        {
            var target = items.FirstOrDefault(x => x.Id == targetId);
            if (target is null) continue;
            inputs[target.Code] =
                built.Values.GetValueOrDefault(target.Code) + targetAmount;
        }
        inputs["COMMISSION_TOTAL"] = byItem.Values.Sum();
        if (string.Equals(settings.ExecutionProviderMode,
                PayrollCommissionProviderModes.ZeroWhenCommission,
                StringComparison.OrdinalIgnoreCase))
            inputs[PayrollProviderCatalog.Execution.VariableName] = 0m;
    }
}
