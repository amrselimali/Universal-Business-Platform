using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class OperatingExpenseRepository
{
    public async Task<Guid> CreateAsync(Guid id, OperatingExpenseInput input, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // عملية فائتة (0380): الشفت المستهدف مغلق تحت المراجعة، وتاريخ
        // المستند يوم الشفت، ويُستثنى من قفل التاريخ لهذا الشفت وحده.
        // النقد خرج فعلاً واتعدّ، فلا فحص متاح حالي يحجزها ثانية؛
        // معاينة المتوقع والفرق قبل الحفظ هي الضابط.
        if (input.MissedShiftId is { } missedShiftId)
            input.DocDate = await ShiftLockGuard.EnsureMissedShiftAsync(
                connection, tx, missedShiftId, input.BranchId, ct);
        else
            // المصروف يتسجل في يومه: ممنوع تاريخ قديم داخل شفت مقفول لنفس الفرع.
            await ShiftLockGuard.EnsureDocDateNotInClosedShiftAsync(connection, tx,
                input.BranchId, input.DocDate, ct);
        await ResolveDefaultsAsync(connection, tx, input, ct);
        await ValidateAsync(connection, tx, input, ct);
        if (input.MissedShiftId is null)
            // لا صرف من خزينة لا يغطي رصيدها الحالي قيمة المصروف.
            await EnsureTreasuryCoversAsync(connection, tx, input, null, ct);

        var total = input.Lines.Sum(l => l.Amount);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO operating_expenses
                (id, branch_id, doc_date, supplier_id, treasury_id, treasury_method_id, notes,
                 employee_id, custom_button_id, total_amount, status, created_by, shift_id)
            VALUES (@id, @branchId, @docDate, @supplierId, @treasuryId, @treasuryMethodId, @notes,
                    @employeeId, @customButtonId, @total, 'DRAFT', @userId, @missedShiftId)
            """, new
        {
            id, branchId = input.BranchId, docDate = input.DocDate.Date, input.SupplierId,
            input.TreasuryId, input.TreasuryMethodId, Notes = Clean(input.Notes),
            employeeId = input.EmployeeId == Guid.Empty ? null : input.EmployeeId,
            customButtonId = input.CustomButtonId == Guid.Empty ? null : input.CustomButtonId,
            total, userId, missedShiftId = input.MissedShiftId
        }, tx, cancellationToken: ct));

        var lineNo = 0;
        foreach (var line in input.Lines)
        {
            lineNo++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO operating_expense_lines
                    (expense_id, line_no, account_id, item_id, unit_id, warehouse_id,
                     cost_center_id, description, quantity, unit_price, amount)
                VALUES (@expenseId, @lineNo, @accountId, @itemId, @unitId, @warehouseId,
                        @costCenterId, @description, @quantity, @unitPrice, @amount)
                """, new
            {
                expenseId = id, lineNo, accountId = line.AccountId, itemId = line.ItemId,
                unitId = line.UnitId, warehouseId = line.WarehouseId,
                costCenterId = line.CostCenterId, description = Clean(line.Description),
                quantity = line.Quantity, unitPrice = line.UnitPrice, amount = line.Amount
            }, tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
        return id;
    }

    public async Task LinkEmployeeAdvanceAsync(Guid expenseId, Guid advanceId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE operating_expenses SET employee_advance_id = @advanceId WHERE id = @expenseId",
            new { expenseId, advanceId }, cancellationToken: ct));
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM operating_expenses WHERE id = @id AND status = 'DRAFT'",
            new { id }, cancellationToken: ct)) > 0;
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
