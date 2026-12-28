using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>قيد فرق تعديل جلسة مُرحَّلة + حذف الجلسة المسودة — 0280.</summary>
public sealed partial class ShiftEditRepository
{
    /// <summary>قيد فرق تعديل جلسة مُرحَّلة: مدين/دائن حساب الموظف مقابل الإيراد والضريبة.</summary>
    private static async Task PostSessionDifferenceAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, SessionEditRow s, Guid employeeId, decimal deltaNet,
        decimal deltaTax, Guid userId, CancellationToken ct)
    {
        var amount = Math.Round(deltaNet + deltaTax, 2, MidpointRounding.AwayFromZero);
        if (amount == 0) return;

        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'sales' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var entryId = Guid.CreateVersion7();
        var docNo = s.DocNo ?? s.Id.ToString("N")[..8];
        var description = $"فرق تعديل جلسة موظف {docNo}";
        var abs = Math.Abs(amount);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, current_date, @docNo, @description, 'draft',
                    'review_adjustment', @sourceId, @abs, @abs, @userId)
            """, new { entryId, journalId, branchId = s.BranchId, docNo, description,
                sourceId = s.Id, abs, userId }, tx, cancellationToken: ct));

        var increase = amount > 0;
        var lines = new List<(Guid Account, decimal Debit, decimal Credit, Guid? Employee)>();
        void Employee(Guid account, decimal value)
        {
            var v = Math.Abs(value);
            if (v == 0) return;
            lines.Add(increase ? (account, v, 0, employeeId) : (account, 0, v, employeeId));
        }
        void Credit(Guid account, decimal value)
        {
            var v = Math.Abs(value);
            if (v == 0) return;
            lines.Add(increase ? (account, 0, v, null) : (account, v, 0, null));
        }

        Employee(s.AccountId, amount);
        Credit(await NeedAccAsync(connection, tx, PostingKeys.SalesRevenue, ct), deltaNet);
        if (deltaTax != 0)
            Credit(await NeedAccAsync(connection, tx, PostingKeys.VatOutput, ct), deltaTax);

        var lineNo = 0;
        foreach (var line in lines)
        {
            lineNo++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entry_lines
                    (id, entry_id, line_no, account_id, description, debit, credit,
                     employee_id, branch_id, entry_date)
                VALUES (@id, @entryId, @lineNo, @accountId, @description, @debit, @credit,
                        @employeeId, @branchId, current_date)
                """, new
            {
                id = Guid.CreateVersion7(), entryId, lineNo, accountId = line.Account,
                description, debit = line.Debit, credit = line.Credit,
                employeeId = line.Employee, branchId = s.BranchId
            }, tx, cancellationToken: ct));
        }

        if (await ShiftPostingGate.TryDeferAsync(connection, tx, s.BranchId, entryId, ct)) return;
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
    }

    /// <summary>
    /// حذف جلسة موظف من «تعديل بيانات الشفت»: المسودة تُحذف بقيدها،
    /// والمرحّلة يُعكس قيدها بقيد عكسي ويُرد مخزونها وبلصاتها وتُلغى
    /// الجلسة، فتختفي من المرتبات والتقارير صافيًا. تُرفض إن استُهلكت
    /// في دورة مرتبات مرحّلة.
    /// </summary>
    private static async Task<ShiftLineDeleteResult> DeleteEmployeeSessionAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineDeleteInput input,
        Guid userId, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<SessionDeleteRow>(
            new CommandDefinition("""
            SELECT es.id AS Id, es.status AS Status, es.journal_entry_id AS EntryId,
                   es.branch_id AS BranchId, es.employee_id AS EmployeeId,
                   es.employee_name AS EmployeeName, es.item_id AS ItemId,
                   es.unit_id AS UnitId, es.warehouse_id AS WarehouseId,
                   es.quantity AS Quantity, es.doc_no AS DocNo,
                   es.session_date AS SessionDate, es.stock_cost AS StockCost,
                   (es.stock_posted_at IS NOT NULL) AS StockPosted,
                   es.metered_asset_id AS MeteredAssetId, es.meter_units AS MeterUnits,
                   (es.meter_posted_at IS NOT NULL) AS MeterPosted,
                   i.category_id AS CategoryId, je.status AS EntryStatus
            FROM employee_sessions es
            JOIN items i ON i.id = es.item_id
            LEFT JOIN journal_entries je ON je.id = es.journal_entry_id
            WHERE es.id = @id AND es.id = @doc FOR UPDATE OF es
            """, new { id = input.LineId ?? input.DocId, doc = input.DocId }, tx,
            cancellationToken: ct));
        if (row is null) throw new NotFoundAppException();
        if (row.Status == EmployeeSessionStatuses.Cancelled)
            throw new ValidationAppException("validation.shift_delete_execution_line");
        var postedRun = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM employee_advance_settlements st
                           JOIN payroll_runs r ON r.id = st.payroll_run_id
                           WHERE st.employee_session_id = @id
                             AND r.status IN ('posted','partially_paid','paid','closed'))
            """, new { id = row.Id }, tx, cancellationToken: ct));
        if (postedRun)
            throw DeleteBlocked("validation.shift_delete_line_in_use",
                new[] { "دورة مرتبات مرحّلة" });

        if (row.EntryStatus != EntryStatuses.Posted)
        {
            if (row.EntryId is { } draftEntryId && row.EntryStatus != EntryStatuses.Draft)
                throw new ValidationAppException("validation.shift_delete_not_draft");
            await DeleteDraftEntryAsync(connection, tx, row.EntryId, ct);
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM employee_sessions WHERE id = @id", new { id = row.Id }, tx,
                cancellationToken: ct));
            return new ShiftLineDeleteResult { Deleted = true, DocumentDeleted = true };
        }

        // قيد عكسي بسطور القيد الأصلي معكوسة، مؤجل للشفت المفتوح أو مرحّل فورًا.
        var entryId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            SELECT @entryId, journal_id, branch_id, current_date, reference,
                   'عكس جلسة موظف — حذف سطر التنفيذ', 'draft',
                   'review_adjustment', @sourceId, total_credit, total_debit, @userId
            FROM journal_entries WHERE id = @originalId
            """, new { entryId, sourceId = row.Id, originalId = row.EntryId, userId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit,
                 customer_id, supplier_id, employee_id, branch_id, entry_date,
                 cost_center_id)
            SELECT gen_random_uuid(), @entryId, line_no, account_id, description,
                   credit, debit, customer_id, supplier_id, employee_id,
                   branch_id, current_date, cost_center_id
            FROM journal_entry_lines WHERE entry_id = @originalId
            """, new { entryId, originalId = row.EntryId }, tx, cancellationToken: ct));
        if (!await ShiftPostingGate.TryDeferAsync(connection, tx, row.BranchId, entryId, ct))
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
                cancellationToken: ct));

        if (row.StockPosted && row.WarehouseId is { } warehouseId)
        {
            var unitCost = row.Quantity == 0 ? 0 : row.StockCost / row.Quantity;
            await EmployeeSessionRepository.PostStockDeltaCoreAsync(connection, tx,
                row.Id, row.BranchId, warehouseId, row.ItemId, row.UnitId,
                row.CategoryId, row.DocNo, -row.Quantity, unitCost, userId, ct);
        }
        if (row.MeterPosted && row.MeteredAssetId is { } assetId && row.MeterUnits != 0)
            await EmployeeSessionRepository.ApplyPostedMeterChangeAsync(connection, tx,
                row.Id, assetId, row.MeterUnits, assetId, 0, row.DocNo,
                row.EmployeeName, userId, ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_sessions SET status = 'cancelled', updated_at = now(),
                updated_by = @userId WHERE id = @id
            """, new { id = row.Id, userId }, tx, cancellationToken: ct));
        return new ShiftLineDeleteResult { Deleted = true };
    }

    private sealed class SessionDeleteRow
    {
        public Guid Id { get; set; }
        public string Status { get; set; } = "";
        public Guid? EntryId { get; set; }
        public Guid BranchId { get; set; }
        public Guid EmployeeId { get; set; }
        public string EmployeeName { get; set; } = "";
        public Guid ItemId { get; set; }
        public Guid UnitId { get; set; }
        public Guid? WarehouseId { get; set; }
        public decimal Quantity { get; set; }
        public string? DocNo { get; set; }
        public DateTime SessionDate { get; set; }
        public decimal StockCost { get; set; }
        public bool StockPosted { get; set; }
        public Guid? MeteredAssetId { get; set; }
        public decimal MeterUnits { get; set; }
        public bool MeterPosted { get; set; }
        public Guid? CategoryId { get; set; }
        public string? EntryStatus { get; set; }
    }
}
