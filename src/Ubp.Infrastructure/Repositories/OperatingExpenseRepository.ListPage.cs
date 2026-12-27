using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Paging;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// صفحة جدول مصروفات التشغيل الموحّد من الخادم (0347): نفس مجموعة
/// الشاشة الحالية تماماً — أحدث 200 مصروف و200 مرتجع لكل فرع مختار،
/// ثم فلاتر النوع والمستحق والملاحظات والترتيب نفسه — لكن لا تصل
/// الشاشة إلا صفوف الصفحة المعروضة (25) بدل كل الصفوف المحمّلة.
/// </summary>
public sealed partial class OperatingExpenseRepository
{
    public async Task<PagedResult<OperatingExpenseListRow>> ListPageAsync(
        IReadOnlyCollection<Guid> branchIds, DateTime? from, DateTime? to,
        string? type, decimal? dueMin, decimal? dueMax, string? notesSearch,
        int page, int pageSize, CancellationToken ct = default)
    {
        var take = pageSize == 25 ? 25 : 25;
        var offset = Math.Max(page - 1, 0) * take;
        Guid? customButtonId = null;
        var includeExpenses = true;
        var includeReturns = true;
        var customNullOnly = false;
        var deferredOnly = false;
        var deductionOnly = false;
        switch (type)
        {
            case null or "":
                break;
            case BuiltinExpenseButtons.PurchaseReturn:
                includeExpenses = false;
                break;
            case BuiltinExpenseButtons.DeferredPayment:
                includeReturns = false;
                deferredOnly = true;
                break;
            case BuiltinExpenseButtons.Expense:
                includeReturns = false;
                customNullOnly = true;
                break;
            case BuiltinExpenseButtons.EmployeeDeduction:
                includeReturns = false;
                deductionOnly = true;
                break;
            case BuiltinExpenseButtons.CashHandover:
            case BuiltinExpenseButtons.EmployeeAdvance:
            case BuiltinExpenseButtons.ItemTransfer:
                includeExpenses = includeReturns = false;
                break;
            default:
                includeReturns = false;
                if (type.StartsWith("custom:", StringComparison.Ordinal) &&
                    Guid.TryParse(type[7..], out var parsed))
                    customButtonId = parsed;
                else
                    includeExpenses = false;
                break;
        }
        var search = string.IsNullOrWhiteSpace(notesSearch)
            ? null
            : "%" + notesSearch.Trim()
                .Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

        const string capped = """
            WITH capped_expenses AS (
                SELECT e.id, e.doc_date, e.created_at, e.custom_button_id, e.employee_advance_id,
                       e.treasury_id, e.total_amount, e.notes,
                       (SELECT string_agg(NULLIF(TRIM(l.description), ''), ' — '
                                          ORDER BY l.line_no)
                        FROM operating_expense_lines l
                        WHERE l.expense_id = e.id) AS description,
                       COALESCE((SELECT SUM(p.amount)
                                 FROM operating_expense_payments p
                                 WHERE p.expense_id = e.id
                                   AND p.status = 'posted'), 0) AS paid_amount,
                       ROW_NUMBER() OVER (PARTITION BY e.branch_id
                           ORDER BY e.doc_date DESC, e.created_at DESC) AS rn
                FROM operating_expenses e
                WHERE e.branch_id = ANY(@branchIds)
                  AND (@from::date IS NULL OR e.doc_date >= @from::date)
                  AND (@to::date IS NULL OR e.doc_date <= @to::date)
            ), capped_returns AS (
                SELECT r.id, r.doc_date, r.created_at, r.notes,
                       ROW_NUMBER() OVER (PARTITION BY r.branch_id
                           ORDER BY r.doc_date DESC, r.created_at DESC) AS rn
                FROM purchase_returns r
                WHERE r.branch_id = ANY(@branchIds)
                  AND (@from::date IS NULL OR r.doc_date >= @from::date)
                  AND (@to::date IS NULL OR r.doc_date <= @to::date)
            ), rows AS (
                SELECT id, false AS is_return, doc_date, created_at,
                       CASE WHEN treasury_id IS NOT NULL THEN 0
                            ELSE GREATEST(total_amount - paid_amount, 0)
                       END AS due_amount
                FROM capped_expenses
                WHERE rn <= 200 AND @includeExpenses
                  AND (NOT @customNullOnly
                       OR (custom_button_id IS NULL AND employee_advance_id IS NULL))
                  AND (NOT @deductionOnly OR employee_advance_id IS NOT NULL)
                  AND (@customButtonId::uuid IS NULL
                       OR custom_button_id = @customButtonId::uuid)
                  AND (NOT @deferredOnly OR paid_amount > 0)
                  AND (@search::varchar IS NULL
                       OR COALESCE(description, '') ILIKE @search ESCAPE '\'
                       OR COALESCE(notes, '') ILIKE @search ESCAPE '\'
                       OR (COALESCE(NULLIF(TRIM(description), ''), '') || ' — ' ||
                           COALESCE(NULLIF(TRIM(notes), ''), ''))
                          ILIKE @search ESCAPE '\')
                UNION ALL
                SELECT id, true, doc_date, created_at, 0
                FROM capped_returns
                WHERE rn <= 200 AND @includeReturns
                  AND (@search::varchar IS NULL
                       OR COALESCE(notes, '') ILIKE @search ESCAPE '\')
            ), filtered AS MATERIALIZED (
                SELECT * FROM rows
                WHERE (@dueMin::numeric IS NULL OR due_amount >= @dueMin::numeric)
                  AND (@dueMax::numeric IS NULL OR due_amount <= @dueMax::numeric)
            )
            """;

        await using var connection = await _factory.OpenAsync(ct);
        var parameters = new
        {
            branchIds = branchIds.ToArray(), from = from?.Date, to = to?.Date,
            includeExpenses, includeReturns, customNullOnly, deferredOnly, deductionOnly,
            customButtonId, search, dueMin, dueMax, take, offset
        };
        var counted = (await connection.QueryAsync<(Guid? Id, bool? IsReturn,
            int Total)>(new CommandDefinition(capped + """
            SELECT p.id AS Id, p.is_return AS IsReturn, t.total AS Total
            FROM (SELECT count(*)::int AS total FROM filtered) t
            LEFT JOIN (SELECT id, is_return, doc_date, created_at FROM filtered
                       ORDER BY doc_date DESC, created_at DESC, is_return
                       LIMIT @take OFFSET @offset) p ON true
            ORDER BY p.doc_date DESC, p.created_at DESC, p.is_return
            """, parameters, cancellationToken: ct))).ToList();
        var pageRows = counted.Where(r => r.Id is not null)
            .Select(r => (Id: r.Id!.Value, IsReturn: r.IsReturn!.Value)).ToList();
        var total = counted.FirstOrDefault().Total;

        var expenseIds = pageRows.Where(r => !r.IsReturn).Select(r => r.Id).ToArray();
        var returnIds = pageRows.Where(r => r.IsReturn).Select(r => r.Id).ToArray();
        var expenses = expenseIds.Length == 0
            ? new Dictionary<Guid, OperatingExpense>()
            : (await connection.QueryAsync<OperatingExpense>(new CommandDefinition(
                $"SELECT {HeaderColumns} {HeaderJoins} WHERE e.id = ANY(@ids)",
                new { ids = expenseIds }, cancellationToken: ct)))
                .ToDictionary(e => e.Id);
        var returns = returnIds.Length == 0
            ? new Dictionary<Guid, PurchaseReturn>()
            : (await connection.QueryAsync<PurchaseReturn>(new CommandDefinition("""
                SELECT r.id AS Id, r.branch_id AS BranchId, b.name_ar AS BranchName,
                       r.doc_no AS DocNo, r.doc_date AS DocDate,
                       r.supplier_id AS SupplierId, s.name_ar AS SupplierName,
                       r.original_document_id AS OriginalDocumentId,
                       r.operating_expense_id AS OperatingExpenseId,
                       COALESCE(d.doc_no, e.doc_no) AS OriginalDocNo,
                       r.source_type AS SourceType, r.return_method AS ReturnMethod,
                       r.treasury_id AS TreasuryId, t.name_ar AS TreasuryName,
                       r.treasury_method_id AS TreasuryMethodId,
                       r.total_amount AS TotalAmount, r.status AS Status,
                       r.notes AS Notes, r.stock_document_id AS StockDocumentId,
                       r.voucher_id AS VoucherId,
                       r.journal_entry_id AS JournalEntryId,
                       r.created_at AS CreatedAt, r.posted_at AS PostedAt
                FROM purchase_returns r
                JOIN branches b ON b.id = r.branch_id
                JOIN suppliers s ON s.id = r.supplier_id
                LEFT JOIN commercial_documents d ON d.id = r.original_document_id
                LEFT JOIN operating_expenses e ON e.id = r.operating_expense_id
                LEFT JOIN treasuries t ON t.id = r.treasury_id
                WHERE r.id = ANY(@ids)
                """, new { ids = returnIds }, cancellationToken: ct)))
                .ToDictionary(r => r.Id);
        // سطور مرتجعات الصفحة دفعة واحدة بدل استعلام لكل مرتجع.
        if (returnIds.Length > 0)
        {
            var lines = await connection.QueryAsync<PurchaseReturnLineRow>(
                new CommandDefinition("""
                SELECT l.return_id AS ReturnId, l.id AS Id, l.line_no AS LineNo,
                       l.original_line_id AS OriginalLineId,
                       l.operating_expense_line_id AS OperatingExpenseLineId,
                       CASE WHEN l.operating_expense_line_id IS NOT NULL
                            THEN 'OPERATING_EXPENSE' ELSE 'INVOICE' END AS SourceType,
                       l.item_id AS ItemId, i.code AS ItemCode, i.name_ar AS ItemName,
                       l.unit_id AS UnitId, l.warehouse_id AS WarehouseId,
                       w.name_ar AS WarehouseName, l.quantity AS Quantity,
                       l.unit_price AS UnitPrice, l.amount AS Amount,
                       l.stock_document_id AS StockDocumentId
                FROM purchase_return_lines l
                JOIN items i ON i.id = l.item_id
                JOIN warehouses w ON w.id = l.warehouse_id
                WHERE l.return_id = ANY(@ids) ORDER BY l.line_no
                """, new { ids = returnIds }, cancellationToken: ct));
            foreach (var group in lines.GroupBy(l => l.ReturnId))
                if (returns.TryGetValue(group.Key, out var purchaseReturn))
                    purchaseReturn.Lines = group.Select(l => new PurchaseReturnLine
                    {
                        Id = l.Id, LineNo = l.LineNo,
                        OriginalLineId = l.OriginalLineId, ItemId = l.ItemId,
                        ItemCode = l.ItemCode, ItemName = l.ItemName,
                        UnitId = l.UnitId, WarehouseId = l.WarehouseId,
                        WarehouseName = l.WarehouseName, Quantity = l.Quantity,
                        UnitPrice = l.UnitPrice, Amount = l.Amount,
                        StockDocumentId = l.StockDocumentId,
                        SourceType = l.SourceType
                    }).ToList();
        }

        var items = pageRows.Select(r => r.IsReturn
            ? new OperatingExpenseListRow(null, returns[r.Id])
            : new OperatingExpenseListRow(expenses[r.Id], null)).ToList();
        return new PagedResult<OperatingExpenseListRow>
        {
            Items = items, Total = total, Page = Math.Max(page, 1), PageSize = take
        };
    }

    /// <summary>أزرار مخصصة موجودة فعلاً في مجموعة الجدول الحالية
    /// (أحدث 200 لكل فرع) لفلتر النوع، حتى غير النشطة منها.</summary>
    public async Task<IReadOnlyList<(Guid Id, string Name)>>
        ListRowCustomButtonsAsync(IReadOnlyCollection<Guid> branchIds,
            DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<(Guid Id, string Name)>(
            new CommandDefinition("""
            WITH capped AS (
                SELECT e.custom_button_id,
                       ROW_NUMBER() OVER (PARTITION BY e.branch_id
                           ORDER BY e.doc_date DESC, e.created_at DESC) AS rn
                FROM operating_expenses e
                WHERE e.branch_id = ANY(@branchIds)
                  AND (@from::date IS NULL OR e.doc_date >= @from::date)
                  AND (@to::date IS NULL OR e.doc_date <= @to::date)
            )
            SELECT DISTINCT btn.id AS Id, btn.name AS Name
            FROM capped c
            JOIN expense_button_definitions btn ON btn.id = c.custom_button_id
            WHERE c.rn <= 200
            """, new
            {
                branchIds = branchIds.ToArray(), from = from?.Date, to = to?.Date
            }, cancellationToken: ct))).ToList();
    }

    private sealed class PurchaseReturnLineRow
    {
        public Guid ReturnId { get; set; }
        public Guid Id { get; set; }
        public int LineNo { get; set; }
        public Guid? OriginalLineId { get; set; }
        public Guid? OperatingExpenseLineId { get; set; }
        public string SourceType { get; set; } = "";
        public Guid ItemId { get; set; }
        public string? ItemCode { get; set; }
        public string? ItemName { get; set; }
        public Guid UnitId { get; set; }
        public Guid WarehouseId { get; set; }
        public string? WarehouseName { get; set; }
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal Amount { get; set; }
        public Guid? StockDocumentId { get; set; }
    }
}
