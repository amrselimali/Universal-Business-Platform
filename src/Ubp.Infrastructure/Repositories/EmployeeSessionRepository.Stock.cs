using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// مخزون منتجات جلسات الموظفين (0282): الخصم بمستند ISSUE وقيد تكلفة عند اعتماد
/// مراجعة الشفت — نفس توقيت ترحيل قيد الجلسة وتنفيذات الحجوزات المسودة، وبنفس
/// آلية StockPostingRepository وسياسة المخزون السالب من إعدادات النظام.
/// </summary>
public sealed partial class EmployeeSessionRepository
{
    private sealed class StockSessionRow
    {
        public Guid Id { get; set; }
        public Guid BranchId { get; set; }
        public Guid WarehouseId { get; set; }
        public Guid ItemId { get; set; }
        public string ItemName { get; set; } = "";
        public Guid UnitId { get; set; }
        public Guid? CategoryId { get; set; }
        public decimal Quantity { get; set; }
        public string? DocNo { get; set; }
        public DateTime SessionDate { get; set; }
    }

    /// <summary>سياسة المخزون السالب القائمة في إعدادات النظام كما هي.</summary>
    internal static async Task<bool> AllowNegativeStockAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT COALESCE((SELECT allow_negative_stock FROM app_settings LIMIT 1), false)",
            transaction: tx, cancellationToken: ct));

    /// <summary>منع تسجيل/زيادة كمية منتج بلا رصيد متاح إن كانت السياسة تمنع السالب.</summary>
    internal static async Task EnsureStockAvailableAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid itemId, string itemName, Guid warehouseId,
        decimal quantity, CancellationToken ct)
    {
        if (await AllowNegativeStockAsync(connection, tx, ct)) return;
        var available = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition(
            "SELECT COALESCE(fn_stock_available(@itemId, @warehouseId), 0)",
            new { itemId, warehouseId }, tx, cancellationToken: ct));
        if (available < quantity)
            throw new ValidationAppException("validation.stock_not_available_detail",
                new Dictionary<string, string>
                {
                    ["item"] = itemName,
                    ["requested"] = quantity.ToString("N4"),
                    ["available"] = available.ToString("N4")
                });
    }

    /// <summary>
    /// خصم مخزون جلسات منتجات الشفت عند اعتماد المراجعة (داخل معاملة الاعتماد،
    /// قبل ترحيل القيود المسودة فتُرحَّل قيود التكلفة مع قيد الجلسة). مكرر النداء آمن:
    /// الجلسة المخصومة (stock_posted_at) لا تُخصم ثانية.
    /// </summary>
    internal static async Task<int> PostStockForShiftCoreAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid shiftId, Guid userId, CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<StockSessionRow>(new CommandDefinition("""
            SELECT es.id AS Id, es.branch_id AS BranchId, es.warehouse_id AS WarehouseId,
                   es.item_id AS ItemId, es.item_name AS ItemName, es.unit_id AS UnitId,
                   i.category_id AS CategoryId, es.quantity AS Quantity,
                   es.doc_no AS DocNo, es.session_date AS SessionDate
            FROM employee_sessions es
            JOIN items i ON i.id = es.item_id
            WHERE es.shift_id = @shiftId AND es.status <> 'cancelled'
              AND i.item_type = 'GOODS' AND es.warehouse_id IS NOT NULL
              AND es.stock_posted_at IS NULL
            ORDER BY es.created_at, es.id
            FOR UPDATE OF es
            """, new { shiftId }, tx, cancellationToken: ct))).ToList();
        if (rows.Count == 0) return 0;

        var allowNegative = await AllowNegativeStockAsync(connection, tx, ct);
        foreach (var row in rows)
        {
            var (documentId, cost) = await PostStockDocumentAsync(connection, tx,
                row.BranchId, row.WarehouseId, row.SessionDate, row.DocNo, row.ItemId,
                row.UnitId, row.Quantity, issue: true, unitCost: 0, userId,
                allowNegative, ct);
            await WriteCostEntryAsync(connection, tx, row.BranchId, shiftId,
                row.SessionDate, row.DocNo, documentId, row.CategoryId, cost,
                reverse: false, userId, ct);
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE employee_sessions
                SET stock_document_id = @documentId, stock_cost = @cost,
                    stock_posted_at = now(), stock_posted_by = @userId,
                    updated_at = now()
                WHERE id = @id
                """, new { documentId, cost, userId, id = row.Id }, tx,
                cancellationToken: ct));
        }
        return rows.Count;
    }

    /// <summary>
    /// فرق مخزون تعديل كمية جلسة منتج مُرحَّلة: زيادة = صرف إضافي، نقص = وارد
    /// بتكلفة الوحدة الأصلية، مع قيد فرق تكلفة يُؤجَّل للشفت المفتوح كقيد فرق الإيراد.
    /// يعيد فرق التكلفة الموقّع لتحديث stock_cost على الجلسة.
    /// </summary>
    internal static async Task<decimal> PostStockDeltaCoreAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid sessionId, Guid branchId, Guid warehouseId,
        Guid itemId, Guid unitId, Guid? categoryId, string? docNo, decimal deltaQuantity,
        decimal originalUnitCost, Guid userId, CancellationToken ct)
    {
        if (deltaQuantity == 0) return 0m;
        var issue = deltaQuantity > 0;
        var allowNegative = await AllowNegativeStockAsync(connection, tx, ct);
        var (documentId, cost) = await PostStockDocumentAsync(connection, tx, branchId,
            warehouseId, DateTime.Today, docNo, itemId, unitId, Math.Abs(deltaQuantity),
            issue, issue ? 0 : Math.Max(originalUnitCost, 0), userId, allowNegative, ct);
        var signedCost = issue ? cost : -cost;

        var entryId = await WriteCostEntryAsync(connection, tx, branchId, shiftId: null,
            DateTime.Today, docNo, documentId, categoryId, cost, reverse: !issue,
            userId, ct);
        if (entryId is { } id &&
            !await ShiftPostingGate.TryDeferAsync(connection, tx, branchId, id, ct))
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_gl_post_entry(@id, @userId)", new { id, userId }, tx,
                cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_sessions
            SET stock_document_id = COALESCE(stock_document_id, @documentId),
                stock_cost = stock_cost + @signedCost, updated_at = now()
            WHERE id = @id
            """, new { documentId, signedCost, id = sessionId }, tx,
            cancellationToken: ct));
        return signedCost;
    }

    /// <summary>مستند مخزون صادر/وارد مُرحَّل بنفس آلية تنفيذ الحجوزات.</summary>
    private static async Task<(Guid DocumentId, decimal Cost)> PostStockDocumentAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid branchId, Guid warehouseId,
        DateTime date, string? docNo, Guid itemId, Guid unitId, decimal quantity,
        bool issue, decimal unitCost, Guid userId, bool allowNegative, CancellationToken ct)
    {
        var documentId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        var note = (issue ? "جلسة موظف " : "عكس جلسة موظف ") +
                   (docNo ?? documentId.ToString("N")[..8]);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO stock_documents
                (id, doc_type, doc_date, branch_id, warehouse_id, status, notes, created_by)
            VALUES (@id, @docType, @date, @branchId, @warehouseId, 'DRAFT', @note, @userId)
            """, new
        {
            id = documentId,
            docType = issue ? StockDocumentTypes.Issue : StockDocumentTypes.Receipt,
            date = date.Date, branchId, warehouseId, note, userId
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO stock_document_lines
                (id, document_id, line_no, direction, item_id, unit_id, conversion_factor,
                 quantity, base_quantity, unit_cost)
            VALUES (@id, @documentId, 1, @direction, @itemId, @unitId, 1, @quantity,
                    @quantity, @unitCost)
            """, new
        {
            id = lineId, documentId, direction = issue ? "OUT" : "IN", itemId, unitId,
            quantity, unitCost
        }, tx, cancellationToken: ct));

        await StockPostingRepository.PostCoreAsync(connection, tx, documentId, userId,
            allowNegative, ct);
        var cost = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition(
            "SELECT COALESCE(total_cost, 0) FROM stock_document_lines WHERE id = @id",
            new { id = lineId }, tx, cancellationToken: ct));
        return (documentId, Math.Abs(cost));
    }

    /// <summary>
    /// قيد تكلفة الجلسة مسودة: مدين تكلفة المخزون / دائن المخزون (حسابات تصنيف
    /// الصنف إن وُجدت وإلا الافتراضية — نفس نمط تنفيذ الحجوزات)، والعكس للنقص.
    /// </summary>
    private static async Task<Guid?> WriteCostEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid? shiftId, DateTime date, string? docNo,
        Guid stockDocumentId, Guid? categoryId, decimal cost, bool reverse, Guid userId,
        CancellationToken ct)
    {
        cost = Math.Round(Math.Abs(cost), 2, MidpointRounding.AwayFromZero);
        if (cost <= 0) return null;
        var category = await connection.QuerySingleOrDefaultAsync<(Guid? Cogs, Guid? Inventory)>(
            new CommandDefinition("""
            SELECT cogs_account_id AS Cogs, inventory_account_id AS Inventory
            FROM item_category_accounts WHERE category_id = @categoryId
            """, new { categoryId }, tx, cancellationToken: ct));
        var cogs = category.Cogs ?? await NeedAccountAsync(connection, tx,
            PostingKeys.StockCogs, ct);
        var inventory = category.Inventory ?? await NeedAccountAsync(connection, tx,
            PostingKeys.StockInventory, ct);
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'stock' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var entryId = Guid.CreateVersion7();
        var reference = docNo ?? stockDocumentId.ToString("N")[..8];
        var description = (reverse ? "عكس تكلفة جلسة موظف " : "تكلفة جلسة موظف ") + reference;
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by, shift_id)
            VALUES (@entryId, @journalId, @branchId, @date, @reference, @description,
                    'draft', 'stock_document', @stockDocumentId, @cost, @cost, @userId, @shiftId)
            """, new
        {
            entryId, journalId, branchId, date = date.Date, reference, description,
            stockDocumentId, cost, userId, shiftId
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit,
                 branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @debit, @description, @cost, 0, @branchId, @date),
                   (@id2, @entryId, 2, @credit, @description, 0, @cost, @branchId, @date)
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
            debit = reverse ? inventory : cogs, credit = reverse ? cogs : inventory,
            description, cost, branchId, date = date.Date
        }, tx, cancellationToken: ct));
        return entryId;
    }
}
