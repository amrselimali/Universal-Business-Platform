using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء معاينة عمولات التنفيذ من PayrollNetCalculationService (0287).</summary>
public sealed partial class PayrollNetCalculationService
{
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

    /// <summary>معاينة عمولة المحرك بلا كتابة دفتر، مع منع ازدواج المزوّد نفسه.</summary>
    private async Task ApplyCommissionPreviewAsync(Employee employee,
        PayrollCommissionSettings? settings, PayrollItem? commissionItem,
        bool commissionActivated, PayrollCalculationInputs built,
        Dictionary<string, decimal> inputs, DateOnly from, DateOnly to,
        CancellationToken ct)
    {
        if (_commissions is null || settings is null
            || !commissionActivated || commissionItem is null) return;
        var preview = await _commissions.PreviewAsync(employee.Id,
            employee.BranchId, from, to, ct);
        inputs[commissionItem.Code] =
            built.Values.GetValueOrDefault(commissionItem.Code) + preview;
        inputs["COMMISSION_TOTAL"] = preview;
        if (string.Equals(settings.ExecutionProviderMode,
                PayrollCommissionProviderModes.ZeroWhenCommission,
                StringComparison.OrdinalIgnoreCase))
            inputs[PayrollProviderCatalog.Execution.VariableName] = 0m;
    }
}
