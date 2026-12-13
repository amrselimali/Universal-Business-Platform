using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من EmployeeAdvanceRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class EmployeeAdvanceRepository
{
    public async Task<EmployeeAdvanceSettlement> SettleAsync(EmployeeAdvanceSettlementInput input,
        Guid userId, CancellationToken ct = default)
    {
        if (input.Amount <= 0) throw new ValidationAppException("validation.advance_amount");
        if (!EmployeeAdvanceSettlementMethods.All.Contains(input.Method))
            throw new ValidationAppException("validation.required_fields");
        if (input.AdvanceId is null && input.SourceLineId is null)
            throw new ValidationAppException("validation.advance_target_required");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        Guid branchId;
        Guid creditAccount;
        Guid? employeeId = input.EmployeeId is { } requested && requested != Guid.Empty
            ? requested
            : null;
        decimal available;
        var method = input.Method;

        if (input.AdvanceId is { } advanceId)
        {
            var advance = await connection.QuerySingleOrDefaultAsync<(Guid EmployeeId, Guid BranchId,
                Guid ChargeAccountId, decimal Amount, decimal Paid, string Status)>(new CommandDefinition("""
                SELECT a.employee_id AS EmployeeId, a.branch_id AS BranchId,
                       a.charge_account_id AS ChargeAccountId, a.amount AS Amount,
                       COALESCE((SELECT SUM(s.amount) FROM employee_advance_settlements s
                                 WHERE s.advance_id = a.id), 0) AS Paid,
                       a.status AS Status
                FROM employee_advances a
                WHERE a.id = @advanceId
                """, new { advanceId }, tx, cancellationToken: ct));
            if (advance.EmployeeId == Guid.Empty)
                throw new ValidationAppException("validation.advance_not_found");
            // التسوية لا تتم إلا على سلفة مصروفة — مسودة بلا قيد لا تُسوَّى (البند 8).
            if (advance.Status != "posted")
                throw new ValidationAppException("validation.advance_not_posted");
            branchId = advance.BranchId;
            employeeId = advance.EmployeeId;
            creditAccount = advance.ChargeAccountId;
            available = advance.Amount - advance.Paid;
        }
        else
        {
            var line = await connection.QuerySingleOrDefaultAsync<(Guid AccountId, Guid BranchId,
                decimal Debit, decimal Credit, decimal Settled, string EntryStatus,
                string? SourceType, Guid? LineEmployeeId)>(new CommandDefinition("""
                SELECT l.account_id AS AccountId, je.branch_id AS BranchId, l.debit AS Debit,
                       l.credit AS Credit,
                       COALESCE((SELECT SUM(s.amount) FROM employee_advance_settlements s
                                 WHERE s.source_line_id = l.id), 0) AS Settled,
                       je.status AS EntryStatus, je.source_type AS SourceType,
                       l.employee_id AS LineEmployeeId
                FROM journal_entry_lines l
                JOIN journal_entries je ON je.id = l.entry_id
                WHERE l.id = @lineId
                """, new { lineId = input.SourceLineId }, tx, cancellationToken: ct));
            if (line.AccountId == Guid.Empty)
                throw new ValidationAppException("validation.line_not_found");
            // تحميل جلسة محجوزة (0283): لا تسوية قبل ترحيل قيده باعتماد الشفت.
            if (line.SourceType == EntrySources.BookingCharge
                && line.EntryStatus != EntryStatuses.Posted)
                throw new ValidationAppException("validation.booking_charge_not_posted");
            branchId = line.BranchId;
            creditAccount = line.AccountId;
            available = Math.Max(line.Debit - line.Credit, 0) - line.Settled;
            if (line.SourceType == EntrySources.BookingCharge)
                employeeId ??= line.LineEmployeeId;
            // التسجيل على حساب موظف مربوط: يُستنتج الموظف فقط إذا كان الحساب مملوكًا لموظف واحد.
            employeeId ??= await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                SELECT e.id FROM employees e
                WHERE e.treatment_account_id = @account AND e.is_active
                  AND (SELECT COUNT(*) FROM employees x
                       WHERE x.treatment_account_id = @account AND x.is_active) = 1
                LIMIT 1
                """, new { account = creditAccount }, tx, cancellationToken: ct));
        }

        if (available <= 0 || input.Amount > available + 0.005m)
            throw new ValidationAppException("validation.advance_over_settle");

        // «ضمن المرتب»: يلزم **دورة مرتبات** و**بند مرتب** (طبيعته تحدد اتجاه القيد)،
        // **ولا يُنشأ أي قيد الآن** — يُنشأ ويُرحَّل عند ترحيل دورة المرتبات فقط — 0236.
        var isPayroll = method == EmployeeAdvanceSettlementMethods.Payroll;
        Guid offsetAccount;
        Guid? treasuryId = null;
        Guid? payrollItemId = null;
        if (isPayroll)
        {
            if (input.PayrollRunId is null)
                throw new ValidationAppException("validation.payroll_run_required");
            // لا يمكن ربط تسوية بدورة مُرحَّلة: الترحيل لا يعيد معالجة التسويات — 0236.
            var runStatus = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT status FROM payroll_runs WHERE id = @id",
                new { id = input.PayrollRunId }, tx, cancellationToken: ct));
            if (runStatus is null)
                throw new ValidationAppException("validation.payroll_run_required");
            if (string.Equals(runStatus, "posted", StringComparison.OrdinalIgnoreCase))
                throw new ValidationAppException("validation.payroll_run_posted");
            if (input.PayrollItemId is not { } requestedItem || requestedItem == Guid.Empty)
                throw new ValidationAppException("validation.payroll_item_required");
            var item = await connection.QuerySingleOrDefaultAsync<(Guid? AccountId, Guid Id, string? Code)>(
                new CommandDefinition("""
                    SELECT account_id AS AccountId, id AS Id, code AS Code
                    FROM payroll_items WHERE id = @id AND is_active
                    """, new { id = requestedItem }, tx, cancellationToken: ct));
            if (item.Id == Guid.Empty)
                throw new ValidationAppException("validation.payroll_item_required");
            if (item.AccountId is null || item.AccountId == Guid.Empty)
            {
                // الحل الحي (ب — فخ 0260): بند خصم مزروع بلا حساب (بذر 0239/0240 بلا
                // افتراضيات) يُحلّ حياً من posting_defaults بنفس ترتيب COALESCE في
                // الميجريشنات، ويُشفى حسابه المخزّن؛ أما بند غير بنود الخصم المزروعة
                // فيبقى رفضه الصريح كما قبل — حسابه هو الطرف المقابل ولا افتراضي له.
                if (item.Code is not null && PayrollLiveDeductionItemCodes.Codes.Contains(item.Code)
                    && await ResolveLiveDeductionAccountAsync(connection, tx, ct) is { } live)
                {
                    await HealItemAccountAsync(connection, tx, item.Id, live, ct);
                    offsetAccount = live;
                }
                else
                    throw new ValidationAppException("validation.payroll_item_account_missing",
                        new Dictionary<string, string>
                        {
                            ["item"] = item.Code ?? "", ["module"] = "payroll"
                        });
            }
            else
                offsetAccount = item.AccountId.Value;
            payrollItemId = requestedItem;
        }
        else
        {
            (offsetAccount, treasuryId) = await ResolveOffsetAccountAsync(connection, tx, input,
                branchId, ct);
        }

        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EMP_ADV_SETTLE'::varchar, @branchId::uuid,
                                        @date::date, 'ADS'::varchar, 6::smallint)
            """, new { branchId, date = input.SettleDate.Date }, tx, cancellationToken: ct));
        var settlementId = Guid.CreateVersion7();
        Guid? entryId = null;
        var description = isPayroll
            ? $"تسوية سلفة موظف ضمن المرتب {docNo}"
            : $"تسوية سلفة موظف {docNo}";

        if (!isPayroll)
        {
            var journalType = method == EmployeeAdvanceSettlementMethods.Cash ? "cash" : "general";
            var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                "SELECT id FROM journals WHERE journal_type = @journalType AND is_active " +
                "ORDER BY sort_order LIMIT 1", new { journalType }, tx, cancellationToken: ct))
                ?? throw new ValidationAppException("validation.journal_not_found");
            var newEntryId = Guid.CreateVersion7();
            entryId = newEntryId;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entries
                    (id, journal_id, branch_id, entry_date, reference, description, status,
                     source_type, source_id, total_debit, total_credit, created_by)
                VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                        'employee_advance_settlement', @settlementId, @amount, @amount, @userId)
                """, new { entryId = newEntryId, journalId, branchId, date = input.SettleDate.Date,
                    docNo, description, settlementId, amount = input.Amount, userId }, tx,
                cancellationToken: ct));

            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entry_lines
                    (id, entry_id, line_no, account_id, description, debit, credit, branch_id,
                     entry_date)
                VALUES (@id1, @entryId, 1, @offsetAccount, @description, @amount, 0, @branchId,
                        @date),
                       (@id2, @entryId, 2, @creditAccount, @description, 0, @amount, @branchId,
                        @date)
                """, new { id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
                    entryId = newEntryId, offsetAccount, creditAccount, description,
                    amount = input.Amount, branchId, date = input.SettleDate.Date }, tx,
                cancellationToken: ct));

            // تحصيل نقدي داخل شفت مفتوح: يبقى القيد مسودة تُعتمد عند اعتماد المراجعة — 0220/0226.
            var deferred = await ShiftPostingGate.TryDeferAsync(connection, tx, branchId,
                newEntryId, ct);
            if (!deferred)
                await connection.ExecuteAsync(new CommandDefinition(
                    "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId = newEntryId, userId },
                    tx, cancellationToken: ct));
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_advance_settlements
                (id, doc_no, branch_id, employee_id, advance_id, source_line_id, installment_id,
                 settle_date, amount, method, treasury_id, offset_account_id, credit_account_id,
                 payroll_run_id, payroll_item_id, journal_entry_id, notes, created_by)
            VALUES (@settlementId, @docNo, @branchId, @employeeId, @advanceId, @sourceLineId,
                    @installmentId, @date, @amount, @method, @treasuryId, @offsetAccount,
                    @creditAccount, @payrollRunId, @payrollItemId, @entryId::uuid, @notes, @userId)
            """, new { settlementId, docNo, branchId, employeeId, advanceId = input.AdvanceId,
                sourceLineId = input.SourceLineId, installmentId = input.InstallmentId,
                date = input.SettleDate.Date, amount = input.Amount, method, treasuryId,
                offsetAccount, creditAccount, payrollRunId = input.PayrollRunId, payrollItemId,
                entryId, notes = input.Notes, userId }, tx, cancellationToken: ct));

        if (input.InstallmentId is { } installmentId)
        {
            var updated = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE employee_advance_installments
                SET paid_amount = paid_amount + @amount,
                    status = CASE WHEN paid_amount + @amount >= amount - 0.005 THEN 'paid'
                                  ELSE 'partial' END
                WHERE id = @installmentId
                """, new { installmentId, amount = input.Amount }, tx, cancellationToken: ct));
            if (updated == 0)
                // قسط جزاء (البند 8): يُحدَّث جدول أقساط الجزاءات بنفس النمط.
                updated = await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE employee_penalty_installments
                    SET paid_amount = paid_amount + @amount,
                        status = CASE WHEN paid_amount + @amount >= amount - 0.005 THEN 'paid'
                                      ELSE 'partial' END
                    WHERE id = @installmentId
                    """, new { installmentId, amount = input.Amount }, tx, cancellationToken: ct));
            if (updated == 0)
                throw new ValidationAppException("validation.installment_not_found");
        }

        await tx.CommitAsync(ct);

        return new EmployeeAdvanceSettlement
        {
            Id = settlementId, DocNo = docNo, BranchId = branchId, EmployeeId = employeeId,
            AdvanceId = input.AdvanceId, SourceLineId = input.SourceLineId,
            SettleDate = input.SettleDate.Date, Amount = input.Amount, Method = method,
            RemainingAmount = Math.Round(available - input.Amount, 4), JournalEntryId = entryId
        };
    }

    public async Task<int> PostPendingPayrollSettlementsAsync(Guid payrollRunId, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var count = await PostPendingPayrollSettlementsAsync(connection, tx, payrollRunId,
            userId, ct);
        await tx.CommitAsync(ct);
        return count;
    }

    /// <summary>
    /// معرّف مصدر قيد تسوية «ضمن المرتب» عند الترحيل (إصلاح أ): أساساً معرّف صف
    /// التسوية نفسه؛ وإن وُجد قيد سابق بنفس المصدر معكوس (بعد إعادة فتح الدورة)
    /// يُشتق معرّف جديد حتمي MD5(معرّف الصف + معرّف القيد المعكوس)، ويتعاقب
    /// الاشتقاق ما دامت توجد قيود معكوسة سابقة — فينجح كل إعادة ترحيل دون أن
    /// يمس الفهرس الفريد حمايةَ الترحيل المكرر المتزامن (قيد حي بنفس المصدر
    /// يمنع إنشاء ثانٍ).
    /// </summary>
    private static async Task<Guid> NextSettlementSourceIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid settlementId, CancellationToken ct)
    {
        var sourceId = settlementId;
        while (true)
        {
            var reversedId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                SELECT id FROM journal_entries
                WHERE source_type = 'employee_advance_settlement' AND source_id = @sourceId
                  AND is_reversed AND reversal_of_id IS NULL
                ORDER BY created_at DESC LIMIT 1
                """, new { sourceId }, tx, cancellationToken: ct));
            if (reversedId is null) return sourceId;
            var bytes = new byte[32];
            settlementId.ToByteArray().CopyTo(bytes, 0);
            reversedId.Value.ToByteArray().CopyTo(bytes, 16);
            sourceId = new Guid(MD5.HashData(bytes));
        }
    }

}
