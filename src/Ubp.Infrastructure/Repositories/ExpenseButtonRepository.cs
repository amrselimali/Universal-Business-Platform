using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IExpenseButtonRepository
{
    Task<IReadOnlyList<ExpenseButtonDefinition>> ListAsync(bool activeOnly,
        CancellationToken ct = default);
    Task<ExpenseButtonDefinition?> GetAsync(Guid id, CancellationToken ct = default);
    Task<Guid> CreateAsync(ExpenseButtonDefinition definition, Guid userId,
        CancellationToken ct = default);
    Task<bool> UpdateAsync(ExpenseButtonDefinition definition, Guid userId,
        CancellationToken ct = default);
    /// <summary>مخزن الفرع الافتراضي ووحدة الصنف الأساسية لسطر مخزني من زر مخصص.</summary>
    Task<(Guid? WarehouseId, Guid? UnitId, string? ItemType)> ItemStockDefaultsAsync(
        Guid branchId, Guid itemId, CancellationToken ct = default);
}

/// <summary>تعريفات أزرار المصروفات المخصصة من الإعدادات (0334).</summary>
public sealed class ExpenseButtonRepository : IExpenseButtonRepository
{
    private readonly IDbConnectionFactory _factory;
    public ExpenseButtonRepository(IDbConnectionFactory factory) => _factory = factory;

    private const string Columns = """
        d.id AS Id, d.name AS Name, d.account_id AS AccountId,
        a.code AS AccountCode, a.name_ar AS AccountName,
        d.sort_order AS SortOrder, d.is_active AS IsActive,
        d.show_date AS ShowDate, d.show_description AS ShowDescription,
        d.show_amount AS ShowAmount, d.show_treasury AS ShowTreasury,
        d.show_on_credit AS ShowOnCredit,
        d.show_supplier AS ShowSupplier, d.show_employee AS ShowEmployee,
        d.show_item AS ShowItem, d.show_quantity AS ShowQuantity,
        d.show_unit_price AS ShowUnitPrice, d.show_cost_center AS ShowCostCenter,
        d.show_notes AS ShowNotes,
        d.default_treasury_id AS DefaultTreasuryId, t.name_ar AS DefaultTreasuryName,
        d.default_supplier_id AS DefaultSupplierId, s.name_ar AS DefaultSupplierName,
        d.default_on_credit AS DefaultOnCredit, d.default_description AS DefaultDescription,
        d.default_amount AS DefaultAmount, d.default_quantity AS DefaultQuantity,
        d.default_unit_price AS DefaultUnitPrice,
        d.default_employee_id AS DefaultEmployeeId, e.name_ar AS DefaultEmployeeName,
        d.default_item_id AS DefaultItemId, i.code AS DefaultItemCode,
        i.name_ar AS DefaultItemName,
        d.default_cost_center_id AS DefaultCostCenterId,
        cc.name_ar AS DefaultCostCenterName, d.default_notes AS DefaultNotes,
        d.label_date AS LabelDate, d.label_description AS LabelDescription, d.label_amount AS LabelAmount, d.label_treasury AS LabelTreasury, d.label_supplier AS LabelSupplier, d.label_employee AS LabelEmployee, d.label_item AS LabelItem, d.label_quantity AS LabelQuantity, d.label_unit_price AS LabelUnitPrice, d.label_cost_center AS LabelCostCenter, d.label_notes AS LabelNotes, d.label_branch AS LabelBranch,
        d.label_on_credit AS LabelOnCredit
        """;

    private const string Joins = """
        FROM expense_button_definitions d
        JOIN accounts a ON a.id = d.account_id
        LEFT JOIN treasuries t ON t.id = d.default_treasury_id
        LEFT JOIN suppliers s ON s.id = d.default_supplier_id
        LEFT JOIN employees e ON e.id = d.default_employee_id
        LEFT JOIN items i ON i.id = d.default_item_id
        LEFT JOIN cost_centers cc ON cc.id = d.default_cost_center_id
        """;

    public async Task<IReadOnlyList<ExpenseButtonDefinition>> ListAsync(bool activeOnly,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<ExpenseButtonDefinition>(new CommandDefinition(
            $"SELECT {Columns} {Joins} WHERE (NOT @activeOnly OR d.is_active) " +
            "ORDER BY d.sort_order, d.name",
            new { activeOnly }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<ExpenseButtonDefinition?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<ExpenseButtonDefinition>(
            new CommandDefinition($"SELECT {Columns} {Joins} WHERE d.id = @id",
                new { id }, cancellationToken: ct));
    }

    public async Task<Guid> CreateAsync(ExpenseButtonDefinition d, Guid userId,
        CancellationToken ct = default)
    {
        var id = Guid.CreateVersion7();
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO expense_button_definitions
                (id, name, account_id, sort_order, is_active,
                 show_date, show_description, show_amount, show_treasury, show_supplier,
                 show_on_credit, show_employee, show_item, show_quantity, show_unit_price, show_cost_center,
                 show_notes, default_treasury_id, default_supplier_id, default_on_credit,
                 default_description, default_amount, default_quantity, default_unit_price,
                 default_employee_id, default_item_id, default_cost_center_id, default_notes,
                 label_date, label_description, label_amount, label_treasury, label_supplier, label_employee, label_item, label_quantity, label_unit_price, label_cost_center, label_notes, label_branch, label_on_credit,
                 created_by)
            VALUES
                (@id, @name, @accountId, @sortOrder, @isActive,
                 @showDate, @showDescription, @showAmount, @showTreasury, @showSupplier,
                 @showOnCredit, @showEmployee, @showItem, @showQuantity, @showUnitPrice, @showCostCenter,
                 @showNotes, @defaultTreasuryId, @defaultSupplierId, @defaultOnCredit,
                 @defaultDescription, @defaultAmount, @defaultQuantity, @defaultUnitPrice,
                 @defaultEmployeeId, @defaultItemId, @defaultCostCenterId, @defaultNotes,
                 @labelDate, @labelDescription, @labelAmount, @labelTreasury, @labelSupplier, @labelEmployee, @labelItem, @labelQuantity, @labelUnitPrice, @labelCostCenter, @labelNotes, @labelBranch, @labelOnCredit,
                 @userId)
            """, Params(id, d, userId), cancellationToken: ct));
        return id;
    }

    public async Task<bool> UpdateAsync(ExpenseButtonDefinition d, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE expense_button_definitions SET
                name = @name, account_id = @accountId, sort_order = @sortOrder,
                is_active = @isActive,
                show_date = @showDate, show_description = @showDescription,
                show_amount = @showAmount, show_treasury = @showTreasury,
                show_on_credit = @showOnCredit,
                show_supplier = @showSupplier, show_employee = @showEmployee,
                show_item = @showItem, show_quantity = @showQuantity,
                show_unit_price = @showUnitPrice, show_cost_center = @showCostCenter,
                show_notes = @showNotes, default_treasury_id = @defaultTreasuryId,
                default_supplier_id = @defaultSupplierId,
                default_on_credit = @defaultOnCredit,
                default_description = @defaultDescription,
                default_amount = @defaultAmount, default_quantity = @defaultQuantity,
                default_unit_price = @defaultUnitPrice,
                default_employee_id = @defaultEmployeeId,
                default_item_id = @defaultItemId,
                default_cost_center_id = @defaultCostCenterId,
                default_notes = @defaultNotes,
                label_date = @labelDate, label_description = @labelDescription, label_amount = @labelAmount, label_treasury = @labelTreasury, label_supplier = @labelSupplier, label_employee = @labelEmployee, label_item = @labelItem, label_quantity = @labelQuantity, label_unit_price = @labelUnitPrice, label_cost_center = @labelCostCenter, label_notes = @labelNotes, label_branch = @labelBranch, label_on_credit = @labelOnCredit,
                updated_at = now(), updated_by = @userId
            WHERE id = @id
            """, Params(d.Id, d, userId), cancellationToken: ct)) > 0;
    }

    public async Task<(Guid? WarehouseId, Guid? UnitId, string? ItemType)>
        ItemStockDefaultsAsync(Guid branchId, Guid itemId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<(Guid?, Guid?, string?)>(
            new CommandDefinition("""
                SELECT (SELECT w.id FROM warehouses w
                        JOIN warehouse_branches wb ON wb.warehouse_id = w.id
                        WHERE wb.branch_id = @branchId AND w.is_active
                        ORDER BY w.code LIMIT 1) AS WarehouseId,
                       i.base_unit_id AS UnitId, i.item_type AS ItemType
                FROM items i WHERE i.id = @itemId AND i.is_active
                """, new { branchId, itemId }, cancellationToken: ct));
    }

    private static object Params(Guid id, ExpenseButtonDefinition d, Guid userId) => new
    {
        id,
        name = d.Name.Trim(),
        accountId = d.AccountId,
        sortOrder = d.SortOrder,
        isActive = d.IsActive,
        showDate = d.ShowDate,
        showDescription = d.ShowDescription,
        showAmount = d.ShowAmount,
        showTreasury = d.ShowTreasury,
        showOnCredit = d.ShowOnCredit,
        showSupplier = d.ShowSupplier,
        showEmployee = d.ShowEmployee,
        showItem = d.ShowItem,
        showQuantity = d.ShowQuantity,
        showUnitPrice = d.ShowUnitPrice,
        showCostCenter = d.ShowCostCenter,
        showNotes = d.ShowNotes,
        defaultTreasuryId = d.DefaultTreasuryId == Guid.Empty ? null : d.DefaultTreasuryId,
        defaultSupplierId = d.DefaultSupplierId == Guid.Empty ? null : d.DefaultSupplierId,
        defaultOnCredit = d.DefaultOnCredit,
        defaultDescription = string.IsNullOrWhiteSpace(d.DefaultDescription)
            ? null : d.DefaultDescription.Trim(),
        defaultAmount = d.DefaultAmount,
        defaultQuantity = d.DefaultQuantity,
        defaultUnitPrice = d.DefaultUnitPrice,
        defaultEmployeeId = d.DefaultEmployeeId == Guid.Empty ? null : d.DefaultEmployeeId,
        defaultItemId = d.DefaultItemId == Guid.Empty ? null : d.DefaultItemId,
        defaultCostCenterId = d.DefaultCostCenterId == Guid.Empty
            ? null : d.DefaultCostCenterId,
        defaultNotes = string.IsNullOrWhiteSpace(d.DefaultNotes)
            ? null : d.DefaultNotes.Trim(),
        userId,
        labelDate = string.IsNullOrWhiteSpace(d.LabelDate) ? null : d.LabelDate.Trim(),
        labelDescription = string.IsNullOrWhiteSpace(d.LabelDescription) ? null : d.LabelDescription.Trim(),
        labelAmount = string.IsNullOrWhiteSpace(d.LabelAmount) ? null : d.LabelAmount.Trim(),
        labelTreasury = string.IsNullOrWhiteSpace(d.LabelTreasury) ? null : d.LabelTreasury.Trim(),
        labelSupplier = string.IsNullOrWhiteSpace(d.LabelSupplier) ? null : d.LabelSupplier.Trim(),
        labelEmployee = string.IsNullOrWhiteSpace(d.LabelEmployee) ? null : d.LabelEmployee.Trim(),
        labelItem = string.IsNullOrWhiteSpace(d.LabelItem) ? null : d.LabelItem.Trim(),
        labelQuantity = string.IsNullOrWhiteSpace(d.LabelQuantity) ? null : d.LabelQuantity.Trim(),
        labelUnitPrice = string.IsNullOrWhiteSpace(d.LabelUnitPrice) ? null : d.LabelUnitPrice.Trim(),
        labelCostCenter = string.IsNullOrWhiteSpace(d.LabelCostCenter) ? null : d.LabelCostCenter.Trim(),
        labelNotes = string.IsNullOrWhiteSpace(d.LabelNotes) ? null : d.LabelNotes.Trim(),
        labelBranch = string.IsNullOrWhiteSpace(d.LabelBranch) ? null : d.LabelBranch.Trim(),
        labelOnCredit = string.IsNullOrWhiteSpace(d.LabelOnCredit) ? null : d.LabelOnCredit.Trim()
    };
}
