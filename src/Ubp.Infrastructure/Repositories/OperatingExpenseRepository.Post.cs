using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class OperatingExpenseRepository
{
    private sealed class PostLine
    {
        public Guid Id { get; set; }
        public int LineNo { get; set; }
        public Guid AccountId { get; set; }
        public Guid? ItemId { get; set; }
        public Guid? UnitId { get; set; }
        public Guid? WarehouseId { get; set; }
        public Guid? CostCenterId { get; set; }
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal Amount { get; set; }
    }

    private sealed class PostHeader
    {
        public Guid Id { get; set; }
        public Guid BranchId { get; set; }
        public DateTime DocDate { get; set; }
        public Guid SupplierId { get; set; }
        public Guid? TreasuryId { get; set; }
        public Guid? TreasuryMethodId { get; set; }
        public decimal TotalAmount { get; set; }
        public string Status { get; set; } = "";
        public string? Notes { get; set; }
    }

    public async Task<OperatingExpense> PostAsync(Guid id, Guid userId, bool allowNegative,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        await PostCoreAsync(connection, tx, id, userId, ct);

        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    /// <summary>
    /// ترحيل مصروف واحد داخل معاملة قائمة (يُستخدم أيضًا من «اعتماد مراجعة الشفت» — 0227).
    /// عند تمرير <paramref name="deferToShiftId"/> تُربط القيود وسند الصرف بالشفت وتبقى
    /// <b>مسودة</b> حتى يرحّلها الاعتماد نفسه، ولا يُعاد فحص رصيد الخزينة (الصرف وقع
    /// فعلاً واحتُسب في عدّ الشفت، فإعادة الفحص قد تمنع الاعتماد).
    /// </summary>
    internal static async Task<Guid> PostCoreAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid id, Guid userId, CancellationToken ct,
        Guid? deferToShiftId = null)
    {
        var head = await connection.QuerySingleOrDefaultAsync<PostHeader>(new CommandDefinition("""
            SELECT id AS Id, branch_id AS BranchId, doc_date AS DocDate, supplier_id AS SupplierId,
                   treasury_id AS TreasuryId, treasury_method_id AS TreasuryMethodId,
                   total_amount AS TotalAmount, status AS Status, notes AS Notes
            FROM operating_expenses WHERE id = @id FOR UPDATE
            """, new { id }, tx, cancellationToken: ct)) ?? throw new NotFoundAppException();

        if (head.Status != OperatingExpenseStatuses.Draft)
            throw new ValidationAppException("validation.expense_not_draft");

        var lines = (await connection.QueryAsync<PostLine>(new CommandDefinition("""
            SELECT id AS Id, line_no AS LineNo, account_id AS AccountId, item_id AS ItemId,
                   unit_id AS UnitId, warehouse_id AS WarehouseId,
                   cost_center_id AS CostCenterId, quantity AS Quantity,
                   unit_price AS UnitPrice, amount AS Amount
            FROM operating_expense_lines WHERE expense_id = @id ORDER BY line_no
            """, new { id }, tx, cancellationToken: ct))).ToList();
        if (lines.Count == 0)
            throw new ValidationAppException("validation.document_has_no_lines");

        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EXPENSE'::varchar, @branchId::uuid, @date::date,
                                        'EXP'::varchar, 6::smallint)
            """, new { branchId = head.BranchId, date = head.DocDate.Date }, tx,
            cancellationToken: ct));

        // فحص الرصيد عند الترحيل أيضًا: قد يكون الرصيد نقص بعد حفظ المسودة.
        // يُتجاوز عند الترحيل الجماعي مع اعتماد الشفت لأن الصرف وقع واحتُسب في العدّ.
        if (deferToShiftId is null)
            await EnsureTreasuryCoversAsync(connection, tx, head.TreasuryId, head.BranchId,
                lines.Sum(l => l.Amount), head.Id, ct, head.TreasuryMethodId);

        var stockDocumentId = await PostStockLinesAsync(connection, tx, head, lines, docNo,
            userId, ct);

        var total = Math.Round(lines.Sum(l => l.Amount), 2, MidpointRounding.AwayFromZero);
        var entryId = await PostExpenseEntryAsync(connection, tx, head, lines, total, docNo,
            userId, ct, deferToShiftId);

        Guid? voucherId = null;
        if (head.TreasuryId is not null)
            voucherId = await PostPaymentAsync(connection, tx, head, total, docNo, userId, ct,
                deferToShiftId);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE operating_expenses
            SET status = 'POSTED', doc_no = @docNo, posted_at = now(), posted_by = @userId,
                journal_entry_id = @entryId, stock_document_id = @stockDocumentId,
                voucher_id = @voucherId, updated_by = @userId
            WHERE id = @id
            """, new { docNo, userId, entryId, stockDocumentId, voucherId, id }, tx,
            cancellationToken: ct));

        return entryId;
    }

    /// <summary>
    /// ترحيل المصروفات التشغيلية **المسودة** التي أُنشئت داخل نافذة الشفت — تُستدعى من
    /// «اعتماد المراجعة» (0227) قبل ترحيل قيود الشفت، فتُنشأ قيود المصروف وسندات الصرف
    /// وتبقى مسودة مربوطة بالشفت ثم يرحّلها الاعتماد نفسه. يُعاد عدد المصروفات المرحّلة.
    /// </summary>
    internal static async Task<int> PostDraftsForShiftAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid shiftId, Guid userId, CancellationToken ct)
    {
        var ids = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT o.id
            FROM operating_expenses o
            JOIN cashier_shifts s ON s.id = @shiftId
            WHERE o.branch_id = s.branch_id
              AND o.status = 'DRAFT'
              AND (o.shift_id = s.id
                   OR (o.shift_id IS NULL AND o.created_at >= s.opened_at
                       AND (s.closed_at IS NULL OR o.created_at <= s.closed_at)))
            ORDER BY o.created_at, o.id
            FOR UPDATE OF o
            """, new { shiftId }, tx, cancellationToken: ct))).ToList();

        foreach (var id in ids)
            await PostCoreAsync(connection, tx, id, userId, ct, shiftId);

        return ids.Count;
    }
}
