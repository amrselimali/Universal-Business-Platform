using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// سداد المصروفات التشغيلية الآجلة على المورد (0340): المصروف بلا خزينة
/// — مسودة كان أو مرحّلاً، بلا اشتراط ترحيل — مستحقه قيمته ناقص سداداته
/// اللاحقة، والسداد لا يرحّل المستند ولا يدخل مخزونه. السداد سند صرف مرحّل وقيد
/// مدين ذمم الموردين/دائن الخزينة أو الوسيط، مرتبط بالمصروف نفسه
/// وبالشفت المفتوح، دون تغيير قيمة المصروف أو قيده الأصلي.
/// </summary>
public sealed partial class OperatingExpenseRepository
{
    private const string DeferredColumns = """
        e.id AS Id, e.branch_id AS BranchId, b.name_ar AS BranchName,
        e.doc_no AS DocNo, e.status AS Status, e.doc_date AS DocDate, e.supplier_id AS SupplierId,
        s.name_ar AS SupplierName,
        NULLIF(TRIM(COALESCE(
            (SELECT string_agg(NULLIF(TRIM(l.description), ''), ' — '
                               ORDER BY l.line_no)
             FROM operating_expense_lines l WHERE l.expense_id = e.id),
            e.notes)), '') AS Description,
        (SELECT string_agg(DISTINCT i.name_ar, ' — ')
         FROM operating_expense_lines l JOIN items i ON i.id = l.item_id
         WHERE l.expense_id = e.id) AS ItemName,
        COALESCE((SELECT SUM(l.quantity) FROM operating_expense_lines l
                  WHERE l.expense_id = e.id), 0) AS Quantity,
        e.notes AS ReceiptNotes,
        e.total_amount AS TotalAmount,
        COALESCE(pay.paid, 0) AS PaidAmount,
        e.total_amount - COALESCE(pay.paid, 0) AS DueAmount
        """;

    private const string DeferredFrom = """
        FROM operating_expenses e
        JOIN branches b ON b.id = e.branch_id
        JOIN suppliers s ON s.id = e.supplier_id
        LEFT JOIN LATERAL (
            SELECT SUM(p.amount) AS paid FROM operating_expense_payments p
            WHERE p.expense_id = e.id AND p.status = 'posted') pay ON true
        WHERE e.treasury_id IS NULL
          AND e.total_amount - COALESCE(pay.paid, 0) > 0
        """;

    public async Task<IReadOnlyList<DeferredExpenseOption>> ListDeferredAsync(
        IReadOnlyCollection<Guid> branchIds, string? search, int limit,
        CancellationToken ct = default)
    {
        var take = limit is < 1 or > 200 ? 50 : limit;
        var text = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%";
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<DeferredExpenseOption>(
            new CommandDefinition($"""
                SELECT {DeferredColumns} {DeferredFrom}
                  AND (@allBranches OR e.branch_id = ANY(@branchIds))
                  AND (@text::text IS NULL
                       OR e.doc_no ILIKE @text OR s.name_ar ILIKE @text
                       OR COALESCE(e.notes, '') ILIKE @text
                       OR EXISTS (SELECT 1 FROM operating_expense_lines l
                                  LEFT JOIN items i ON i.id = l.item_id
                                  WHERE l.expense_id = e.id
                                    AND (COALESCE(l.description, '') ILIKE @text
                                         OR COALESCE(i.name_ar, '') ILIKE @text
                                         OR COALESCE(i.code, '') ILIKE @text)))
                ORDER BY e.doc_date, e.created_at
                LIMIT @take
                """, new
            {
                allBranches = branchIds.Count == 0,
                branchIds = branchIds.ToArray(), text, take
            }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<DeferredExpenseOption?> GetDeferredAsync(Guid id,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        // التفاصيل تظهر حتى لو سُدد كلياً بعد الاختيار، فيقرأ المستحق صفراً.
        var option = await connection.QuerySingleOrDefaultAsync<DeferredExpenseOption>(
            new CommandDefinition($"""
                SELECT {DeferredColumns}
                FROM operating_expenses e
                JOIN branches b ON b.id = e.branch_id
                JOIN suppliers s ON s.id = e.supplier_id
                LEFT JOIN LATERAL (
                    SELECT SUM(p.amount) AS paid FROM operating_expense_payments p
                    WHERE p.expense_id = e.id AND p.status = 'posted') pay ON true
                WHERE e.id = @id AND e.treasury_id IS NULL
                """, new { id }, cancellationToken: ct));
        if (option is null) return null;
        option.Payments = await LoadPaymentsAsync(connection, null, id, ct);
        return option;
    }

    private static async Task<IReadOnlyList<OperatingExpensePayment>> LoadPaymentsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid expenseId,
        CancellationToken ct)
    {
        var rows = await connection.QueryAsync<OperatingExpensePayment>(
            new CommandDefinition("""
                SELECT p.id AS Id, p.expense_id AS ExpenseId, p.branch_id AS BranchId,
                       p.supplier_id AS SupplierId, p.treasury_id AS TreasuryId,
                       t.name_ar AS TreasuryName,
                       p.treasury_method_id AS TreasuryMethodId,
                       p.voucher_id AS VoucherId, v.doc_no AS VoucherNo,
                       p.journal_entry_id AS JournalEntryId, p.shift_id AS ShiftId,
                       p.amount AS Amount, p.doc_date AS DocDate, p.notes AS Notes,
                       p.status AS Status, p.created_at AS CreatedAt
                FROM operating_expense_payments p
                JOIN treasuries t ON t.id = p.treasury_id
                JOIN vouchers v ON v.id = p.voucher_id
                WHERE p.expense_id = @expenseId
                ORDER BY p.doc_date, p.created_at
                """, new { expenseId }, tx, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<OperatingExpensePayment> PayDeferredAsync(
        OperatingExpensePaymentInput input, Guid userId, CancellationToken ct = default)
    {
        var amount = Math.Round(input.Amount, 2, MidpointRounding.AwayFromZero);
        if (input.ExpenseId == Guid.Empty || input.TreasuryId == Guid.Empty
            || amount <= 0)
            throw new ValidationAppException("validation.deferred_payment_amount");
        if (input.DocDate.Date > DateTime.Today.AddDays(1))
            throw new ValidationAppException("validation.expense_date_invalid");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var head = await connection.QuerySingleOrDefaultAsync<PostHeader>(
            new CommandDefinition("""
                SELECT id AS Id, branch_id AS BranchId, doc_date AS DocDate,
                       supplier_id AS SupplierId, treasury_id AS TreasuryId,
                       treasury_method_id AS TreasuryMethodId,
                       total_amount AS TotalAmount, status AS Status, notes AS Notes
                FROM operating_expenses WHERE id = @id FOR UPDATE
                """, new { id = input.ExpenseId }, tx, cancellationToken: ct))
            ?? throw new NotFoundAppException();
        if (head.TreasuryId is not null)
            throw new ValidationAppException("validation.deferred_payment_not_deferred");

        var paid = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(amount), 0) FROM operating_expense_payments
            WHERE expense_id = @id AND status = 'posted'
            """, new { id = head.Id }, tx, cancellationToken: ct));
        var due = Math.Round(head.TotalAmount - paid, 2, MidpointRounding.AwayFromZero);
        if (due <= 0)
            throw new ValidationAppException("validation.deferred_payment_settled");
        if (amount > due)
            throw new ValidationAppException("validation.deferred_payment_exceeds_due",
                new Dictionary<string, string>
                {
                    ["due"] = due.ToString("N2"), ["amount"] = amount.ToString("N2")
                });

        // عملية فائتة (0380): سداد داخل شفت مغلق تحت المراجعة بتاريخ
        // يوم الشفت ومربوط به، ويُستثنى من قفل التاريخ لهذا الشفت وحده.
        if (input.MissedShiftId is { } missedShift)
            input.DocDate = await ShiftLockGuard.EnsureMissedShiftAsync(
                connection, tx, missedShift, head.BranchId, ct);
        else
            await ShiftLockGuard.EnsureDocDateNotInClosedShiftAsync(connection, tx,
                head.BranchId, input.DocDate, ct);

        var methodId = input.TreasuryMethodId
                       ?? await DefaultMethodIdAsync(connection, tx, input.TreasuryId, ct)
                       ?? throw new ValidationAppException(
                           "validation.treasury_method_not_found");
        var method = await connection.QuerySingleOrDefaultAsync<(Guid AccountId,
            Guid? ClearingAccountId, string TreasuryType, Guid BranchId,
            bool IsCompanyWide, bool Linked)>(new CommandDefinition("""
            SELECT t.account_id AS AccountId, m.clearing_account_id AS ClearingAccountId,
                   t.treasury_type AS TreasuryType, t.branch_id AS BranchId,
                   t.is_company_wide AS IsCompanyWide,
                   EXISTS (SELECT 1 FROM treasury_branches tb
                           WHERE tb.treasury_id = t.id
                             AND tb.branch_id = @branchId) AS Linked
            FROM treasury_methods m JOIN treasuries t ON t.id = m.treasury_id
            WHERE m.id = @methodId AND m.treasury_id = @treasuryId
              AND m.is_active AND t.is_active
            """, new { methodId, treasuryId = input.TreasuryId, branchId = head.BranchId },
            tx, cancellationToken: ct));
        if (method.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.treasury_method_not_found");
        if (!method.IsCompanyWide && method.BranchId != head.BranchId && !method.Linked)
            throw new ValidationAppException("validation.treasury_branch_mismatch");

        // حارس النقدية المتاحة على الخزينة في فرع المصروف؛ طريقة الوسيط
        // لا تمس نقد الدرج فيتجاوزها الحارس نفسه. الفائتة نقدها خرج
        // واتعدّ فلا فحص متاح حالي يحجزها ثانية (0380).
        if (input.MissedShiftId is null)
            await EnsureTreasuryCoversAsync(connection, tx, input.TreasuryId,
                head.BranchId, amount, null, ct, methodId);

        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT doc_no FROM operating_expenses WHERE id = @id",
            new { id = head.Id }, tx, cancellationToken: ct)) ?? "";
        var partyName = await connection.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT name_ar FROM suppliers WHERE id = @id", new { id = head.SupplierId },
            tx, cancellationToken: ct));
        var shiftId = input.MissedShiftId
                      ?? await ShiftPostingGate.DeferralShiftIdAsync(connection, tx,
                          head.BranchId, ct);
        // المسودة بلا رقم مستند بعد: بديله تاريخها ووسمها في ملاحظة السند.
        var notes = string.IsNullOrWhiteSpace(input.Notes)
            ? string.IsNullOrWhiteSpace(docNo)
                ? $"سداد مصروف آجل — مسودة {head.DocDate:yyyy-MM-dd}"
                : $"سداد مصروف آجل {docNo}"
            : input.Notes.Trim();

        var voucherId = Guid.CreateVersion7();
        var voucherNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('PAY'::varchar, @branchId::uuid, @date::date,
                                        'PAY'::varchar, 6::smallint)
            """, new { branchId = head.BranchId, date = input.DocDate.Date }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO vouchers
                (id, branch_id, doc_date, status, voucher_type, party_type, party_id,
                 party_name, treasury_id, total_amount, fee_total, notes, created_by,
                 shift_id)
            VALUES (@id, @branchId, @docDate, 'draft', 'payment', 'S', @supplierId,
                    @partyName, @treasuryId, @amount, 0, @notes, @userId, @shiftId)
            """, new
        {
            id = voucherId, branchId = head.BranchId, docDate = input.DocDate.Date,
            supplierId = head.SupplierId, partyName, treasuryId = input.TreasuryId,
            amount, notes, userId, shiftId
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO voucher_lines (voucher_id, line_no, treasury_method_id, amount,
                                       fee_amount)
            VALUES (@voucherId, 1, @methodId, @amount, 0)
            """, new { voucherId, methodId, amount }, tx, cancellationToken: ct));

        var payable = await NeedAsync(connection, tx, PostingKeys.SupplierPayable, ct);
        var cashAccount = method.ClearingAccountId ?? method.AccountId;
        var gl = new List<EntryLine>
        {
            new(payable, amount, 0, head.SupplierId),
            new(cashAccount, 0, amount)
        };
        var journalType = method.TreasuryType == TreasuryTypes.Cash ? "cash" : "bank";
        var entryId = await PostEntryAsync(connection, tx, journalType, head.BranchId,
            input.DocDate, voucherNo, notes, gl, userId, "voucher", voucherId, ct,
            input.MissedShiftId);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE vouchers SET status = 'posted', doc_no = @voucherNo,
                posted_at = now(), posted_by = @userId, journal_entry_id = @entryId,
                updated_by = @userId
            WHERE id = @voucherId
            """, new { voucherNo, userId, entryId, voucherId }, tx,
            cancellationToken: ct));

        var paymentId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO operating_expense_payments
                (id, expense_id, branch_id, supplier_id, treasury_id,
                 treasury_method_id, voucher_id, journal_entry_id, shift_id, amount,
                 doc_date, notes, status, created_by)
            VALUES (@paymentId, @expenseId, @branchId, @supplierId, @treasuryId,
                    @methodId, @voucherId, @entryId, @shiftId, @amount, @docDate,
                    @notes, 'posted', @userId)
            """, new
        {
            paymentId, expenseId = head.Id, branchId = head.BranchId,
            supplierId = head.SupplierId, treasuryId = input.TreasuryId, methodId,
            voucherId, entryId, shiftId, amount, docDate = input.DocDate.Date, notes,
            userId
        }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        await using var read = await _factory.OpenAsync(ct);
        return (await LoadPaymentsAsync(read, null, head.Id, ct))
            .Single(p => p.Id == paymentId);
    }
}
