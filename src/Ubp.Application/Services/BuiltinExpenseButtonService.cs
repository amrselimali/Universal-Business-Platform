using System.Globalization;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تعريف أزرار شاشة مصروفات تشغيلية الحالية (0338/0339): إظهار واسم
/// مخصص وخلايا بتعليم/افتراضي/اسم عرض. غير المعلّمة لا تصل قيمتها لمن
/// بلا صلاحية إظهار الافتراضيات، والسيرفر يفرض قيمتها الافتراضية.
/// </summary>
public sealed class BuiltinExpenseButtonService
{
    private readonly IBuiltinExpenseButtonRepository _repo;
    private readonly PermissionService _permissions;
    private readonly ISettingsService _settings;
    private readonly AuditService _audit;

    public BuiltinExpenseButtonService(IBuiltinExpenseButtonRepository repo,
        PermissionService permissions, ISettingsService settings, AuditService audit)
    {
        _repo = repo; _permissions = permissions; _settings = settings; _audit = audit;
    }

    /// <summary>التعريفات كاملة مدمجة بالافتراضي الحالي، مع إخفاء قيم غير
    /// المعلّمة عمن بلا صلاحية الافتراضيات.</summary>
    public async Task<IReadOnlyList<BuiltinButtonDefinition>> ListAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.View, ct: ct);
        var canDefaults = await _permissions.HasAsync(actor,
            ScreenCodes.OperatingExpenses, ActionCodes.ShowExpenseButtonDefaults, ct);
        var saved = await _repo.ListAsync(ct);
        var settings = await _settings.GetAsync(ct);
        return BuiltinExpenseButtons.Keys.Select(key =>
        {
            var definition = saved.FirstOrDefault(d => d.ButtonKey == key)
                             ?? new BuiltinButtonDefinition
                             {
                                 ButtonKey = key,
                                 SortOrder = BuiltinExpenseButtons.DefaultSortOrder(key)
                             };
            // إظهار الشاشة من تعريف الزر، وبغياب التعريف من مفتاح الإعدادات.
            if (saved.All(d => d.ButtonKey != key))
                definition.ShowInScreen = key switch
                {
                    BuiltinExpenseButtons.Expense => settings.ShowExpenseButton,
                    BuiltinExpenseButtons.CashHandover => settings.ShowCashHandoverButton,
                    BuiltinExpenseButtons.EmployeeAdvance => settings.ShowEmployeeAdvanceButton,
                    BuiltinExpenseButtons.ItemTransfer => settings.ShowItemTransferButton,
                    BuiltinExpenseButtons.PurchaseReturn =>
                        settings.ShowPurchaseReturnButton,
                    _ => true
                };
            definition.Cells = BuiltinExpenseButtons.Cells(key).Select(catalog =>
            {
                var cell = definition.Cells.FirstOrDefault(c => c.CellKey == catalog.Key)
                           ?? new BuiltinButtonCell
                               { ButtonKey = key, CellKey = catalog.Key };
                cell.CanShowDefaults = canDefaults;
                if (!cell.Show && !canDefaults)
                {
                    cell.DefaultValue = null;
                    cell.Label = null;
                }
                return cell;
            }).ToList();
            return definition;
        }).ToList();
    }

    public async Task SaveAsync(ActorContext actor, BuiltinButtonDefinition definition,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SettingsGeneral,
            ActionCodes.Edit, ct: ct);
        if (!BuiltinExpenseButtons.Keys.Contains(definition.ButtonKey))
            throw new ValidationAppException("validation.required_fields");
        definition.CustomName = Blank(definition.CustomName);
        var catalog = BuiltinExpenseButtons.Cells(definition.ButtonKey)
            .Select(c => c.Key).ToHashSet();
        definition.Cells = definition.Cells
            .Where(c => catalog.Contains(c.CellKey))
            .Select(c => new BuiltinButtonCell
            {
                ButtonKey = definition.ButtonKey, CellKey = c.CellKey, Show = c.Show,
                DefaultValue = Blank(c.DefaultValue), Label = Blank(c.Label)
            }).ToList();
        await _repo.SaveAsync(definition, ct);
        await _audit.WriteAsync(actor, "builtin_expense_buttons", definition.ButtonKey,
            "UPDATE", null, definition, ct);
    }

    /// <summary>حارس إظهار الزر: مطفي بلا صلاحية إعدادات يرفض الإنشاء.</summary>
    public async Task EnsureShownAsync(ActorContext actor, string button,
        CancellationToken ct = default)
    {
        var definition = (await ListAsync(actor, ct))
            .First(d => d.ButtonKey == button);
        if (definition.ShowInScreen) return;
        if (await _permissions.HasAsync(actor, ScreenCodes.SettingsGeneral,
                ActionCodes.Edit, ct))
            return;
        throw new ValidationAppException("validation.expense_button_hidden");
    }

    private async Task<BuiltinButtonCell?> HiddenCellAsync(ActorContext actor,
        string button, string cell, CancellationToken ct)
    {
        if (await _permissions.HasAsync(actor, ScreenCodes.OperatingExpenses,
                ActionCodes.ShowExpenseButtonDefaults, ct))
            return null;
        var definition = (await _repo.ListAsync(ct))
            .FirstOrDefault(d => d.ButtonKey == button);
        var found = definition?.Cells.FirstOrDefault(c => c.CellKey == cell);
        return found is { Show: false } ? found : null;
    }

    /// <summary>هل الخلية مخفية عن هذا المستخدم وما قيمتها الافتراضية
    /// المضبوطة إن وُجدت — لاستعمال السيرفر وحده، لا تُعرض القيمة.</summary>
    public async Task<(bool Hidden, string? DefaultValue)> HiddenDefaultAsync(
        ActorContext actor, string button, string cell, CancellationToken ct = default)
    {
        var hidden = await HiddenCellAsync(actor, button, cell, ct);
        return hidden is null ? (false, null) : (true, hidden.DefaultValue);
    }

    /// <summary>قيمة خلية غير معلّمة من التعريف لمن بلا صلاحية الافتراضيات.</summary>
    public async Task<string?> ResolveTextAsync(ActorContext actor, string button,
        string cell, string? submitted, CancellationToken ct = default) =>
        (await HiddenCellAsync(actor, button, cell, ct))?.DefaultValue ?? submitted;

    public async Task<Guid?> ResolveGuidAsync(ActorContext actor, string button,
        string cell, Guid? submitted, CancellationToken ct = default)
    {
        var hidden = await HiddenCellAsync(actor, button, cell, ct);
        return hidden is null ? submitted
            : Guid.TryParse(hidden.DefaultValue, out var value) ? value : submitted;
    }

    public async Task<decimal> ResolveDecimalAsync(ActorContext actor, string button,
        string cell, decimal submitted, CancellationToken ct = default)
    {
        var hidden = await HiddenCellAsync(actor, button, cell, ct);
        return hidden is null ? submitted
            : decimal.TryParse(hidden.DefaultValue, NumberStyles.Any,
                CultureInfo.InvariantCulture, out var value) ? value : submitted;
    }

    public async Task<int?> ResolveIntAsync(ActorContext actor, string button,
        string cell, int? submitted, CancellationToken ct = default)
    {
        var hidden = await HiddenCellAsync(actor, button, cell, ct);
        return hidden is null ? submitted
            : int.TryParse(hidden.DefaultValue, out var value) ? value : submitted;
    }

    public async Task<bool> ResolveBoolAsync(ActorContext actor, string button,
        string cell, bool submitted, CancellationToken ct = default)
    {
        var hidden = await HiddenCellAsync(actor, button, cell, ct);
        return hidden is null ? submitted
            : bool.TryParse(hidden.DefaultValue, out var value) ? value : submitted;
    }

    public async Task<DateTime> ResolveDateAsync(ActorContext actor, string button,
        string cell, DateTime submitted, CancellationToken ct = default)
    {
        var hidden = await HiddenCellAsync(actor, button, cell, ct);
        return hidden is null ? submitted
            : DateTime.TryParse(hidden.DefaultValue, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var value) ? value.Date : submitted;
    }

    private static string? Blank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
