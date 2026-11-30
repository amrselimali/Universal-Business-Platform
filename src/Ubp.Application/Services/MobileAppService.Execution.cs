using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>تنفيذ جلسة من الأبلكيشن: نفس قواعد نافذة التنفيذ في الموقع (BookingExecutionService).</summary>
public sealed partial class MobileAppService
{
    public async Task<MobileExecutionForm> GetExecutionFormAsync(ActorContext actor,
        Guid bookingLineId, CancellationToken ct = default)
    {
        await RequireActionAsync(actor, MobileAppCatalog.Reservations, MobileAppCatalog.ActionExecute, ct);
        var preview = await _executions.GetPreviewAsync(actor, bookingLineId, ct);
        var employees = await _masterData.EmployeeOptionsForBranchesAsync(actor,
            new[] { preview.BranchId }, ct);
        var reserved = !ItemExecutionModes.IsDirect(preview.ExecutionMode);
        return new MobileExecutionForm
        {
            BookingLineId = bookingLineId, CustomerName = preview.CustomerName,
            ItemName = preview.ItemName, RemainingQty = preview.RemainingQty,
            EmployeeRequired = reserved && preview.ItemType == "SERVICE",
            DefaultEmployeeId = preview.EmployeeId is { } e && employees.Any(x => x.Id == e) ? e : null,
            MeterRequired = reserved && preview.ItemIsMetered,
            UnitsLabel = preview.UnitsColumnLabel,
            Employees = employees.Select(x => new MobileOptionItem(x.Id, x.NameAr)).ToList(),
            MeterAssets = preview.MeterAssets
                .Select(a => new MobileOptionItem(a.Id, $"{a.NameAr} ({a.Code})")).ToList()
        };
    }

    public async Task<BookingExecutionResult> ExecuteAsync(ActorContext actor, Guid bookingLineId,
        MobileExecuteRequest request, CancellationToken ct = default)
    {
        var form = await GetExecutionFormAsync(actor, bookingLineId, ct);
        if (request.Quantity <= 0 || request.Quantity > form.RemainingQty)
            throw new ValidationAppException("validation.quantity_invalid");
        if (form.EmployeeRequired && request.EmployeeId is null)
            throw new ValidationAppException("validation.execution_employee_required");
        if (request.EmployeeId is { } employee && form.Employees.All(x => x.Id != employee))
            throw new ValidationAppException("validation.execution_employee_required");
        if (form.MeterRequired && (request.MeteredAssetId is null || request.MeterUnits <= 0))
            throw new ValidationAppException("validation.meter_value_invalid");
        return await _executions.ExecuteAsync(actor, new BookingExecutionInput
        {
            BookingLineId = bookingLineId, Quantity = request.Quantity,
            MeteredAssetId = form.MeterRequired ? request.MeteredAssetId : null,
            MeterUnits = form.MeterRequired ? request.MeterUnits : 0,
            UnitsColumnLabel = form.UnitsLabel,
            EmployeeId = request.EmployeeId
        }, ct);
    }

    private async Task<MobileScreenConfig> RequireScreenAsync(string key, CancellationToken ct)
    {
        var screen = (await GetConfigCoreAsync(ct)).Screens.FirstOrDefault(s => s.Key == key);
        if (screen is not { Enabled: true })
            throw new ForbiddenException("mobile_app.screen_disabled");
        return screen;
    }

    private async Task RequireActionAsync(ActorContext actor, string screenKey, string action,
        CancellationToken ct)
    {
        var screen = await RequireScreenAsync(screenKey, ct);
        if (!screen.Actions.Contains(action))
            throw new ForbiddenException("mobile_app.action_disabled");
        if (!await IsActionAllowedAsync(actor, MobileAppCatalog.Find(screenKey)!, action, ct))
            throw new ForbiddenException();
    }

    /// <summary>ربط عملية الأبلكيشن بصلاحية الموقع المقابلة.</summary>
    private Task<bool> IsActionAllowedAsync(ActorContext actor, MobileScreenDefinition screen,
        string action, CancellationToken ct) => action switch
    {
        MobileAppCatalog.ActionExecute => _permissions.HasAsync(actor, screen.ScreenCode,
            ActionCodes.Execute, ct),
        _ => Task.FromResult(false)
    };
}
