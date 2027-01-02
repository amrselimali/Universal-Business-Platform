using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IOperatingExpenseRepository
{
    Task<IReadOnlyList<OperatingExpense>> ListAsync(Guid? branchId,
        IReadOnlyCollection<Guid> branchIds, Guid? supplierId, DateTime? from, DateTime? to,
        string? status, int limit, CancellationToken ct = default);
    Task<PagedResult<OperatingExpenseListRow>> ListPageAsync(
        IReadOnlyCollection<Guid> branchIds, DateTime? from, DateTime? to,
        string? type, decimal? dueMin, decimal? dueMax, string? notesSearch,
        int page, int pageSize, CancellationToken ct = default);
    Task<IReadOnlyList<(Guid Id, string Name)>> ListRowCustomButtonsAsync(
        IReadOnlyCollection<Guid> branchIds, DateTime? from, DateTime? to,
        CancellationToken ct = default);
    Task<OperatingExpense?> GetAsync(Guid id, CancellationToken ct = default);
    Task<Guid> CreateAsync(Guid id, OperatingExpenseInput input, Guid userId,
        CancellationToken ct = default);
    Task UpdateAsync(Guid id, OperatingExpenseInput input, Guid userId,
        CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
    Task<OperatingExpense> PostAsync(Guid id, Guid userId, bool allowNegative,
        CancellationToken ct = default);
    Task<IReadOnlyList<DeferredExpenseOption>> ListDeferredAsync(
        IReadOnlyCollection<Guid> branchIds, string? search, int limit,
        CancellationToken ct = default);
    Task<DeferredExpenseOption?> GetDeferredAsync(Guid id,
        CancellationToken ct = default);
    Task<OperatingExpensePayment> PayDeferredAsync(OperatingExpensePaymentInput input,
        Guid userId, CancellationToken ct = default);
    Task LinkEmployeeAdvanceAsync(Guid expenseId, Guid advanceId,
        CancellationToken ct = default);
}

/// <summary>
/// مستند المصروفات التشغيلية: سطور حرّة على شجرة الحسابات (+ بنود مخزنية اختيارية)،
/// يُرحَّل على حساب المورد (آجل) أو يُسدد فورًا من خزينة/طريقة دفع بسند صرف داخل نفس المعاملة.
/// </summary>
public sealed partial class OperatingExpenseRepository : IOperatingExpenseRepository
{
    private readonly IDbConnectionFactory _factory;
    public OperatingExpenseRepository(IDbConnectionFactory factory) => _factory = factory;

    private const string HeaderColumns = """
        e.id AS Id, e.branch_id AS BranchId, b.name_ar AS BranchName, e.doc_no AS DocNo,
        e.doc_date AS DocDate, e.supplier_id AS SupplierId, s.name_ar AS SupplierName,
        e.treasury_id AS TreasuryId, t.name_ar AS TreasuryName,
        e.treasury_method_id AS TreasuryMethodId, m.name_ar AS MethodName,
        e.employee_id AS EmployeeId, emp.name_ar AS EmployeeName,
        e.custom_button_id AS CustomButtonId, btn.name AS CustomButtonName,
        e.employee_advance_id AS EmployeeAdvanceId, e.shift_id AS ShiftId,
        (SELECT string_agg(NULLIF(TRIM(l.description), ''), ' — '
                           ORDER BY l.line_no)
         FROM operating_expense_lines l WHERE l.expense_id = e.id) AS Description,
        e.notes AS Notes, e.total_amount AS TotalAmount, e.status AS Status,
        e.journal_entry_id AS JournalEntryId, e.stock_document_id AS StockDocumentId,
        e.voucher_id AS VoucherId, e.created_at AS CreatedAt, e.posted_at AS PostedAt,
        COALESCE((SELECT SUM(p.amount) FROM operating_expense_payments p
                  WHERE p.expense_id = e.id AND p.status = 'posted'), 0) AS PaidAmount
        """;

    private const string HeaderJoins = """
        FROM operating_expenses e
        JOIN branches b ON b.id = e.branch_id
        JOIN suppliers s ON s.id = e.supplier_id
        LEFT JOIN treasuries t ON t.id = e.treasury_id
        LEFT JOIN treasury_methods m ON m.id = e.treasury_method_id
        LEFT JOIN employees emp ON emp.id = e.employee_id
        LEFT JOIN expense_button_definitions btn ON btn.id = e.custom_button_id
        """;

    public async Task<IReadOnlyList<OperatingExpense>> ListAsync(Guid? branchId,
        IReadOnlyCollection<Guid> branchIds, Guid? supplierId, DateTime? from, DateTime? to,
        string? status, int limit, CancellationToken ct = default)
    {
        var take = limit is < 1 or > 500 ? 200 : limit;
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<OperatingExpense>(new CommandDefinition($"""
            SELECT {HeaderColumns} {HeaderJoins}
            WHERE (@allBranches
                   OR e.branch_id = ANY(@branchIds))
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId::uuid)
              AND (@supplierId::uuid IS NULL OR e.supplier_id = @supplierId::uuid)
              AND (@from::date IS NULL OR e.doc_date >= @from::date)
              AND (@to::date IS NULL OR e.doc_date <= @to::date)
              AND (@status::varchar IS NULL OR e.status = @status::varchar)
            ORDER BY e.doc_date DESC, e.created_at DESC
            LIMIT @take
            """, new
        {
            allBranches = branchIds.Count == 0,
            branchIds = branchIds.ToArray(),
            branchId,
            supplierId,
            from = from?.Date,
            to = to?.Date,
            status,
            take
        }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<OperatingExpense?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var expense = await connection.QuerySingleOrDefaultAsync<OperatingExpense>(
            new CommandDefinition($"SELECT {HeaderColumns} {HeaderJoins} WHERE e.id = @id",
                new { id }, cancellationToken: ct));
        if (expense is null) return null;
        expense.Lines = await LoadLinesAsync(connection, id, ct);
        return expense;
    }

    public async Task UpdateAsync(Guid id, OperatingExpenseInput input, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // تغيير تاريخ المصروف إلى تاريخ قديم داخل شفت مقفول ممنوع؛ إبقاء تاريخه
        // الأصلي كما هو لا يمنعه القفل (المستند اتسجل في يومه أصلاً).
        var storedDate = await connection.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
            "SELECT doc_date FROM operating_expenses WHERE id = @id", new { id }, tx,
            cancellationToken: ct));
        if (storedDate is null || storedDate.Value.Date != input.DocDate.Date)
            await ShiftLockGuard.EnsureDocDateNotInClosedShiftAsync(connection, tx,
                input.BranchId, input.DocDate, ct);

        await ResolveDefaultsAsync(connection, tx, input, ct);
        await ValidateAsync(connection, tx, input, ct);
        // استبعاد إجمالي المستند الحالي من المصروفات المسودة قبل فحص الرصيد.
        await EnsureTreasuryCoversAsync(connection, tx, input, id, ct);

        var totalAmount = input.Lines.Sum(l => l.Amount);

        var updatedRows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE operating_expenses
            SET branch_id = @branchId,
                doc_date = @docDate,
                supplier_id = @supplierId,
                treasury_id = @treasuryId,
                treasury_method_id = @treasuryMethodId,
                notes = @notes,
                total_amount = @totalAmount
            WHERE id = @id
              AND status = 'DRAFT'
            """, new
        {
            id,
            branchId = input.BranchId,
            docDate = input.DocDate.Date,
            input.SupplierId,
            input.TreasuryId,
            input.TreasuryMethodId,
            notes = Clean(input.Notes),
            totalAmount
        }, tx, cancellationToken: ct));

        if (updatedRows == 0)
            throw new InvalidOperationException("Operating expense not found or not in Draft status.");

        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM operating_expense_lines
            WHERE expense_id = @expenseId
            """, new { expenseId = id }, tx, cancellationToken: ct));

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
                expenseId = id,
                lineNo,
                accountId = line.AccountId,
                itemId = line.ItemId,
                unitId = line.UnitId,
                warehouseId = line.WarehouseId,
                costCenterId = line.CostCenterId,
                description = Clean(line.Description),
                quantity = line.Quantity,
                unitPrice = line.UnitPrice,
                amount = line.Amount
            }, tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
    }

    private static async Task<IReadOnlyList<OperatingExpenseLine>> LoadLinesAsync(
        NpgsqlConnection connection, Guid expenseId, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<OperatingExpenseLine>(new CommandDefinition("""
            SELECT l.id AS Id, l.line_no AS LineNo, l.account_id AS AccountId,
                   a.code AS AccountCode, a.name_ar AS AccountName,
                   l.item_id AS ItemId, i.code AS ItemCode, i.name_ar AS ItemName,
                   l.unit_id AS UnitId, l.warehouse_id AS WarehouseId,
                   w.name_ar AS WarehouseName, l.cost_center_id AS CostCenterId,
                   c.name_ar AS CostCenterName, l.description AS Description,
                   l.quantity AS Quantity, l.unit_price AS UnitPrice, l.amount AS Amount,
                   l.stock_document_id AS StockDocumentId
            FROM operating_expense_lines l
            JOIN accounts a ON a.id = l.account_id
            LEFT JOIN items i ON i.id = l.item_id
            LEFT JOIN warehouses w ON w.id = l.warehouse_id
            LEFT JOIN cost_centers c ON c.id = l.cost_center_id
            WHERE l.expense_id = @expenseId
            ORDER BY l.line_no
            """, new { expenseId }, cancellationToken: ct));
        return rows.ToList();
    }
}