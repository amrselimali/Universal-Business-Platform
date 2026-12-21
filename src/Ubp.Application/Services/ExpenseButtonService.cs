using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// أزرار مصروفات مخصصة من الإعدادات (0334): تعريف الزر (اسمه وحسابه وخلاياه
/// وافتراضياته) من إعدادات الشركة، وضغطه في شاشة «مصروفات تشغيلية» يفتح
/// سطر تسجيل بخلاياه فقط وينشئ مستند مصروف تشغيلي عادي بنفس حساباته
/// وترحيله مع الشفت وفحص النقدية والصلاحيات.
/// </summary>
public sealed class ExpenseButtonService
{
    private readonly IExpenseButtonRepository _buttons;
    private readonly OperatingExpenseService _expenses;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public ExpenseButtonService(IExpenseButtonRepository buttons,
        OperatingExpenseService expenses, PermissionService permissions, AuditService audit)
    {
        _buttons = buttons;
        _expenses = expenses;
        _permissions = permissions;
        _audit = audit;
    }

    /// <summary>الأزرار النشطة بترتيبها لشاشة المصروفات التشغيلية.</summary>
    public async Task<IReadOnlyList<ExpenseButtonDefinition>> ListActiveAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.View, ct: ct);
        try { return await _buttons.ListAsync(activeOnly: true, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    /// <summary>كل الأزرار للإعدادات (نشطة وغير نشطة).</summary>
    public async Task<IReadOnlyList<ExpenseButtonDefinition>> ListAllAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SettingsGeneral,
            ActionCodes.View, ct: ct);
        try { return await _buttons.ListAsync(activeOnly: false, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    /// <summary>إضافة زر جديد أو تعديل قائم (ومنه إلغاء التفعيل) من الإعدادات.</summary>
    public async Task<ExpenseButtonDefinition> SaveAsync(ActorContext actor,
        ExpenseButtonDefinition definition, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SettingsGeneral,
            ActionCodes.Edit, ct: ct);
        ValidateDefinition(definition);
        try
        {
            if (definition.Id == Guid.Empty)
            {
                definition.Id = await _buttons.CreateAsync(definition, actor.UserId, ct);
            }
            else if (!await _buttons.UpdateAsync(definition, actor.UserId, ct))
            {
                throw new NotFoundAppException();
            }
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        var saved = await _buttons.GetAsync(definition.Id, ct)
                    ?? throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "expense_button_definitions", saved.Id.ToString(),
            "UPSERT", null, saved, ct);
        return saved;
    }

    private static void ValidateDefinition(ExpenseButtonDefinition d)
    {
        if (string.IsNullOrWhiteSpace(d.Name) || d.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.expense_button_definition");
        // مستند المصروف يحتاج مورداً دائماً: إن لم تظهر خلية المورد في سطر
        // التسجيل وجب مورد افتراضي في تعريف الزر.
        if (!d.ShowSupplier && (d.DefaultSupplierId is null || d.DefaultSupplierId == Guid.Empty))
            throw new ValidationAppException("validation.expense_button_supplier");
        // قيمة المصروف تأتي من خلية المبلغ أو من الكمية × سعر الوحدة.
        if (!d.ShowAmount && !(d.ShowQuantity && d.ShowUnitPrice))
            throw new ValidationAppException("validation.expense_button_amount");
    }

    /// <summary>
    /// حفظ مصروف من سطر تسجيل زر مخصص: الحساب من تعريف الزر، والخلايا غير
    /// المعرفة لا تُقرأ، والإلزامي حسب التعريف، ثم مستند عادي بكل قواعده.
    /// </summary>
    public async Task<OperatingExpense> CreateExpenseAsync(ActorContext actor, Guid buttonId,
        CustomExpenseInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.Create, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);

        ExpenseButtonDefinition button;
        try
        {
            button = await _buttons.GetAsync(buttonId, ct)
                     ?? throw new NotFoundAppException();
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        if (!button.IsActive)
            throw new ValidationAppException("validation.expense_button_inactive");

        var supplierId = (button.ShowSupplier ? input.SupplierId : null)
                         ?? button.DefaultSupplierId;
        if (supplierId is null || supplierId == Guid.Empty)
            throw new ValidationAppException("validation.expense_supplier_required");
        if (button.ShowEmployee && (input.EmployeeId is null || input.EmployeeId == Guid.Empty))
            throw new ValidationAppException("validation.expense_button_employee");

        var onCredit = button.ShowTreasury
            ? input.OnCredit ?? button.DefaultOnCredit
            : button.DefaultOnCredit;
        var treasuryId = onCredit
            ? null
            : (button.ShowTreasury ? input.TreasuryId : null) ?? button.DefaultTreasuryId;
        if (!onCredit && (treasuryId is null || treasuryId == Guid.Empty))
            throw new ValidationAppException("validation.expense_payment_incomplete");

        var quantity = button.ShowQuantity ? input.Quantity ?? 0 : 1;
        var unitPrice = button.ShowUnitPrice
            ? input.UnitPrice ?? 0
            : button.ShowAmount ? input.Amount ?? 0 : 0;
        if (button.ShowAmount && !button.ShowUnitPrice)
            unitPrice = quantity > 0 ? Math.Round((input.Amount ?? 0) / quantity, 4) : 0;
        if (quantity <= 0 || unitPrice <= 0)
            throw new ValidationAppException("validation.expense_amount_required");

        Guid? itemId = null, unitId = null, warehouseId = null;
        if (button.ShowItem)
        {
            if (input.ItemId is null || input.ItemId == Guid.Empty)
                throw new ValidationAppException("validation.expense_button_item");
            var defaults = await _buttons.ItemStockDefaultsAsync(
                input.BranchId, input.ItemId.Value, ct);
            if (defaults.ItemType != "GOODS" || defaults.WarehouseId is null
                || defaults.UnitId is null)
                throw new ValidationAppException("validation.expense_stock_line_incomplete");
            itemId = input.ItemId;
            unitId = defaults.UnitId;
            warehouseId = defaults.WarehouseId;
        }

        var description = (button.ShowDescription ? input.Description : null)
                          ?? button.DefaultDescription ?? button.Name;
        var expenseInput = new OperatingExpenseInput
        {
            BranchId = input.BranchId,
            DocDate = (button.ShowDate ? input.DocDate : null) ?? DateTime.Today,
            SupplierId = supplierId.Value,
            TreasuryId = treasuryId,
            Notes = button.ShowNotes ? input.Notes : null,
            EmployeeId = button.ShowEmployee ? input.EmployeeId : null,
            CustomButtonId = button.Id,
            Lines = new List<OperatingExpenseLineInput>
            {
                new()
                {
                    // حساب الزر المخصص دائماً، لا الحساب الافتراضي العام.
                    AccountId = itemId is null ? button.AccountId : Guid.Empty,
                    ItemId = itemId,
                    UnitId = unitId,
                    WarehouseId = warehouseId,
                    CostCenterId = button.ShowCostCenter ? input.CostCenterId : null,
                    Description = description,
                    Quantity = quantity,
                    UnitPrice = unitPrice
                }
            }
        };
        return await _expenses.CreateAsync(actor, expenseInput, ct);
    }
}
