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

    /// <summary>
    /// الأزرار النشطة بترتيبها لشاشة المصروفات التشغيلية: تظهر لكل مستخدم
    /// له صلاحية الشاشة. قيم الخلايا غير المعلّمة لا تصل إلى واجهة من بلا
    /// صلاحية إظهار الخلايا الافتراضية (0335)، وتتطبق في السيرفر عند الحفظ.
    /// </summary>
    public async Task<IReadOnlyList<ExpenseButtonDefinition>> ListActiveAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.View, ct: ct);
        var canShowDefaults = await CanShowDefaultsAsync(actor, ct);
        try
        {
            var buttons = await _buttons.ListAsync(activeOnly: true, ct);
            foreach (var button in buttons)
            {
                button.CanShowDefaults = canShowDefaults;
                if (!canShowDefaults) StripHiddenDefaults(button);
            }
            return buttons;
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    private Task<bool> CanShowDefaultsAsync(ActorContext actor, CancellationToken ct) =>
        _permissions.HasAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.ShowExpenseButtonDefaults, ct);

    /// <summary>حجب قيم الخلايا غير المعلّمة عمن بلا صلاحية إظهارها.</summary>
    private static void StripHiddenDefaults(ExpenseButtonDefinition b)
    {
        if (!b.ShowDate) b.LabelDate = null;
        if (!b.ShowDescription) { b.DefaultDescription = null; b.LabelDescription = null; }
        if (!b.ShowAmount) { b.DefaultAmount = null; b.LabelAmount = null; }
        if (!b.ShowTreasury)
        {
            b.DefaultTreasuryId = null;
            b.DefaultTreasuryName = null;
            b.LabelTreasury = null;
        }
        if (!b.ShowOnCredit)
        {
            b.DefaultOnCredit = false;
            b.LabelOnCredit = null;
        }
        if (!b.ShowSupplier)
        {
            b.DefaultSupplierId = null;
            b.DefaultSupplierName = null;
            b.LabelSupplier = null;
        }
        if (!b.ShowEmployee)
        {
            b.DefaultEmployeeId = null;
            b.DefaultEmployeeName = null;
            b.LabelEmployee = null;
        }
        if (!b.ShowItem)
        {
            b.DefaultItemId = null;
            b.DefaultItemCode = null;
            b.DefaultItemName = null;
            b.LabelItem = null;
        }
        if (!b.ShowQuantity) { b.DefaultQuantity = null; b.LabelQuantity = null; }
        if (!b.ShowUnitPrice) { b.DefaultUnitPrice = null; b.LabelUnitPrice = null; }
        if (!b.ShowCostCenter)
        {
            b.DefaultCostCenterId = null;
            b.DefaultCostCenterName = null;
            b.LabelCostCenter = null;
        }
        if (!b.ShowNotes) { b.DefaultNotes = null; b.LabelNotes = null; }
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
        // قيمة المصروف تأتي من خلية مبلغ/سعر وحدة معلّمة، أو من قيمة
        // افتراضية لخلية غير معلّمة تتطبق في السيرفر (0335).
        if (!d.ShowAmount && !d.ShowUnitPrice
            && d.DefaultAmount is not > 0 && d.DefaultUnitPrice is not > 0)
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

        // الخلية المعلّمة تظهر للكل؛ غير المعلّمة لا يراها ولا يغيّرها إلا
        // صاحب صلاحية إظهار الخلايا الافتراضية، وبغيرها تتطبق قيمة التعريف
        // في السيرفر مهما أرسل الطلب (0335).
        var canShowDefaults = await CanShowDefaultsAsync(actor, ct);
        bool Visible(bool shown) => shown || canShowDefaults;

        var supplierId = (Visible(button.ShowSupplier) ? input.SupplierId : null)
                         ?? button.DefaultSupplierId;
        if (supplierId is null || supplierId == Guid.Empty)
            throw new ValidationAppException("validation.expense_supplier_required");
        var employeeId = (Visible(button.ShowEmployee) ? input.EmployeeId : null)
                         ?? button.DefaultEmployeeId;
        if (button.ShowEmployee && (employeeId is null || employeeId == Guid.Empty))
            throw new ValidationAppException("validation.expense_button_employee");

        // آجل خلية مستقلة عن الخزينة: تفعيله لا يطلب خزينة، وإطفاؤه يطلب
        // خزينة مدفوعاً بها (معلّمة أو افتراضية).
        var onCredit = Visible(button.ShowOnCredit)
            ? input.OnCredit ?? button.DefaultOnCredit
            : button.DefaultOnCredit;
        var treasuryId = onCredit
            ? null
            : (Visible(button.ShowTreasury) ? input.TreasuryId : null)
              ?? button.DefaultTreasuryId;
        if (!onCredit && (treasuryId is null || treasuryId == Guid.Empty))
            throw new ValidationAppException("validation.expense_payment_incomplete");

        var quantity = (Visible(button.ShowQuantity) ? input.Quantity : null)
                       ?? button.DefaultQuantity ?? 1;
        var amount = (Visible(button.ShowAmount) ? input.Amount : null)
                     ?? button.DefaultAmount;
        var unitPriceInput = (Visible(button.ShowUnitPrice) ? input.UnitPrice : null)
                             ?? button.DefaultUnitPrice;
        // سعر وحدة معلّم يحكم القيمة؛ بغيره المبلغ (معلّماً أو افتراضياً أو
        // غيّره صاحب الصلاحية) يقسم على الكمية، وبغيابهما سعر الوحدة الافتراضي.
        var unitPrice = button.ShowUnitPrice
            ? unitPriceInput ?? 0
            : amount is { } amountValue
                ? quantity > 0 ? Math.Round(amountValue / quantity, 4) : 0
                : unitPriceInput ?? 0;
        if (quantity <= 0 || unitPrice <= 0)
            throw new ValidationAppException("validation.expense_amount_required");

        Guid? itemId = null, unitId = null, warehouseId = null;
        var chosenItemId = (Visible(button.ShowItem) ? input.ItemId : null)
                           ?? button.DefaultItemId;
        if (button.ShowItem && (chosenItemId is null || chosenItemId == Guid.Empty))
            throw new ValidationAppException("validation.expense_button_item");
        if (chosenItemId is { } chosenItem && chosenItem != Guid.Empty)
        {
            var defaults = await _buttons.ItemStockDefaultsAsync(
                input.BranchId, chosenItem, ct);
            if (defaults.ItemType != "GOODS" || defaults.WarehouseId is null
                || defaults.UnitId is null)
                throw new ValidationAppException("validation.expense_stock_line_incomplete");
            itemId = chosenItem;
            unitId = defaults.UnitId;
            warehouseId = defaults.WarehouseId;
        }

        var description = (Visible(button.ShowDescription) ? input.Description : null)
                          ?? button.DefaultDescription ?? button.Name;
        var expenseInput = new OperatingExpenseInput
        {
            BranchId = input.BranchId,
            DocDate = (Visible(button.ShowDate) ? input.DocDate : null) ?? DateTime.Today,
            SupplierId = supplierId.Value,
            TreasuryId = treasuryId,
            Notes = Visible(button.ShowNotes) ? input.Notes : button.DefaultNotes,
            EmployeeId = employeeId,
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
                    CostCenterId = Visible(button.ShowCostCenter)
                        ? input.CostCenterId : button.DefaultCostCenterId,
                    Description = description,
                    Quantity = quantity,
                    UnitPrice = unitPrice
                }
            }
        };
        return await _expenses.CreateAsync(actor, expenseInput, ct);
    }
}
