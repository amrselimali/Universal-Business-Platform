using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollOperationsRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class PayrollOperationsRepository
{
    public async Task<IReadOnlyList<DuePenaltyRow>> ListDuePenaltiesAsync(Guid employeeId,
        DateOnly from, DateOnly to, Guid? payrollRunId = null, CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);

        // بخطة تقسيط: الأقساط المستحقة في الفترة فقط.
        var installments = (await connection.QueryAsync<DuePenaltyInstallmentRaw>(
            new CommandDefinition("""
                SELECT i.id AS InstallmentId, i.penalty_id AS PenaltyId,
                       p.source_line_id AS SourceLineId, p.branch_id AS BranchId,
                       p.debit_account_id AS DebitAccountId,
                       i.due_date AS DueDate, i.no AS No,
                       i.amount AS InstallmentAmount, i.paid_amount AS InstallmentPaid,
                       COALESCE(bc.employee_charge_type, p.kind) AS Kind,
                       p.amount - COALESCE((SELECT SUM(s.amount)
                                            FROM employee_advance_settlements s
                                            WHERE s.source_line_id = p.source_line_id), 0)
                           AS PenaltyRemaining
                FROM employee_penalty_installments i
                JOIN employee_penalties p ON p.id = i.penalty_id
                LEFT JOIN booking_charges bc ON bc.penalty_id = p.id
                WHERE p.employee_id = @employeeId AND p.doc_date <= @to
                  AND p.source_line_id IS NOT NULL
                  AND i.superseded_at IS NULL AND i.status IN ('open', 'partial')
                  AND i.due_date BETWEEN @from AND @to
                ORDER BY i.due_date, i.no
                """, new { employeeId, from, to }, cancellationToken: ct))).ToList();

        // بلا خطة تقسيط: المتبقي كاملاً مرة واحدة.
        var noPlan = (await connection.QueryAsync<DuePenaltyRaw>(new CommandDefinition("""
            SELECT p.id AS PenaltyId, p.source_line_id AS SourceLineId,
                   p.branch_id AS BranchId, p.debit_account_id AS DebitAccountId,
                   p.doc_date AS DueDate,
                   COALESCE(bc.employee_charge_type, p.kind) AS Kind,
                   p.amount - COALESCE((SELECT SUM(s.amount)
                                        FROM employee_advance_settlements s
                                        WHERE s.source_line_id = p.source_line_id), 0)
                       AS PenaltyRemaining
            FROM employee_penalties p
            LEFT JOIN booking_charges bc ON bc.penalty_id = p.id
            WHERE p.employee_id = @employeeId AND p.doc_date <= @to
              AND p.source_line_id IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM employee_penalty_installments i
                              WHERE i.penalty_id = p.id AND i.superseded_at IS NULL)
            """, new { employeeId, to }, cancellationToken: ct))).ToList();

        var due = new List<DuePenaltyRow>();
        foreach (var group in installments.GroupBy(x => x.PenaltyId))
        {
            var budget = group.First().PenaltyRemaining;
            foreach (var row in group.OrderBy(x => x.DueDate).ThenBy(x => x.No))
            {
                var take = Math.Min(row.InstallmentAmount - row.InstallmentPaid, budget);
                if (take <= 0) continue;
                budget -= take;
                due.Add(new DuePenaltyRow(row.PenaltyId, row.SourceLineId, row.InstallmentId,
                    row.BranchId, row.DebitAccountId, take,
                    DateOnly.FromDateTime(row.DueDate), row.Kind));
            }
        }
        foreach (var row in noPlan.Where(x => x.PenaltyRemaining > 0))
            due.Add(new DuePenaltyRow(row.PenaltyId, row.SourceLineId, null,
                row.BranchId, row.DebitAccountId, row.PenaltyRemaining,
                DateOnly.FromDateTime(row.DueDate), row.Kind));

        // إعادة حساب دورة محسوبة — نفس منطق الأقساط أعلاه: الجزاء/القسط المستهلك فيها
        // صار مسوّى فتستثنيه القائمة أعلاه فيرجع الخصم 0 — فيُضاف مبلغ استهلاك هذه
        // الدورة نفسها (صف origin='engine' عليها)، مدموجاً في صف الجزاء نفسه. بلا حذف.
        if (payrollRunId is { } penaltyRunId)
            await MergeRunConsumedPenaltiesAsync(connection, penaltyRunId, employeeId, due, ct);
        return due;
    }

    /// <summary>يدمج مبالغ استهلاك هذه الدورة نفسها (origin='engine') في قائمة الجزاءات
    /// المستحقة: المفتاح (InstallmentId للقسط، أو SourceLineId للجزاء بلا خطة)؛
    /// جزاء ظهر في القائمتين يُجمع مبلغاه في صف واحد.</summary>
    private static async Task MergeRunConsumedPenaltiesAsync(Npgsql.NpgsqlConnection connection,
        Guid runId, Guid employeeId, List<DuePenaltyRow> due, CancellationToken ct)
    {
        var consumed = await connection.QueryAsync<DuePenaltyRaw>(new CommandDefinition("""
            SELECT p.id AS PenaltyId, s.source_line_id AS SourceLineId,
                   s.installment_id AS InstallmentId, s.branch_id AS BranchId,
                   s.credit_account_id AS DebitAccountId, s.amount AS PenaltyRemaining,
                   COALESCE(i.due_date, p.doc_date) AS DueDate,
                   COALESCE(bc.employee_charge_type, p.kind) AS Kind
            FROM employee_advance_settlements s
            JOIN employee_penalties p ON p.source_line_id = s.source_line_id
            LEFT JOIN employee_penalty_installments i ON i.id = s.installment_id
            LEFT JOIN booking_charges bc ON bc.penalty_id = p.id
            WHERE s.payroll_run_id = @runId AND s.origin = 'engine'
              AND s.employee_id = @employeeId AND s.source_line_id IS NOT NULL
            """, new { runId, employeeId }, cancellationToken: ct));
        var byKey = due.ToDictionary(x => (x.InstallmentId, x.SourceLineId));
        foreach (var row in consumed)
        {
            var key = (row.InstallmentId, row.SourceLineId);
            if (byKey.TryGetValue(key, out var existing))
            {
                var index = due.IndexOf(existing);
                var merged = existing with { DueAmount = existing.DueAmount + row.PenaltyRemaining };
                due[index] = merged;
                byKey[key] = merged;
            }
            else
            {
                var added = new DuePenaltyRow(row.PenaltyId, row.SourceLineId, row.InstallmentId,
                    row.BranchId, row.DebitAccountId, row.PenaltyRemaining,
                    DateOnly.FromDateTime(row.DueDate), row.Kind);
                due.Add(added);
                byKey.Add(key, added);
            }
        }
    }

    public async Task<IReadOnlyList<OutstandingAdvanceRow>> ListOutstandingAdvancesAsync(
        Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await QueryOutstandingAdvancesAsync(connection, null, employeeId, ct);
    }

    public async Task<IReadOnlyList<OutstandingPenaltyRow>> ListOutstandingPenaltiesAsync(
        Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await QueryOutstandingPenaltiesAsync(connection, null, employeeId, ct);
    }

    /// <summary>
    /// بعد اعتماد تسوية نهائية: تُصفَّر السلف والجزاءات القائمة بصفوف تسوية (method='payroll'،
    /// بلا قيد الآن — قيدها وظيفة لاحقة)، والجزاء المقسّط تُغلق أقساطه معه. بلا حذف.
    /// </summary>
    public async Task<int> CloseOutstandingForFinalSettlementAsync(Guid employeeId,
        DateOnly settleDate, Guid userId, CancellationToken ct = default)
    {
        var rows = await CloseOutstandingForFinalSettlementAsync(null, null, employeeId,
            settleDate, userId, ct);
        return rows.Count;
    }

    /// <summary>
    /// تصفير القائم داخل اتصال/معاملة خارجية — ليتحد مع قيد التصفية وإنهاء الخدمة
    /// في معاملة الاعتماد الواحدة (البند 5). يعيد صفوف التسوية المنشأة (بفرع كل صف
    /// وحسابه الدائن ومبلغه) ليرحّل قيد تصفيتها في نفس المعاملة بدل
    /// <c>journal_entry_id = NULL</c>؛ الجزاء بلا <c>source_line_id</c> يُترك كما هو.
    /// هذا التخطي للصفوف القديمة فقط (قبل ميجريشن 0257): الجزاء الجديد بلا سطر
    /// مصدر مرفوض عند الإنشاء بتريجر قاعدة البيانات
    /// <c>trg_employee_penalty_require_source_line</c>، فلا ينشأ صف جديد بلا
    /// سطر؛ والصفوف القديمة NULL تُراجَع عبر سكربت الفحص الحي (لا تُخترَع لها سطور).
    /// </summary>
    public async Task<IReadOnlyList<FinalSettlementClearingRow>>
        CloseOutstandingForFinalSettlementAsync(Npgsql.NpgsqlConnection? connection,
            Npgsql.NpgsqlTransaction? tx, Guid employeeId, DateOnly settleDate, Guid userId,
            CancellationToken ct = default)
    {
        var ownsConnection = connection is null;
        connection ??= await _factory.OpenAsync(ct);
        try
        {
            var ownsTx = tx is null;
            tx ??= await connection.BeginTransactionAsync(ct);
            try
            {
                var created = await CloseOutstandingCoreAsync(connection, tx, employeeId,
                    settleDate, userId, ct);
                if (ownsTx) await tx.CommitAsync(ct);
                return created;
            }
            catch
            {
                if (ownsTx) await tx.RollbackAsync(ct);
                throw;
            }
        }
        finally
        {
            if (ownsConnection) await connection.DisposeAsync();
        }
    }

    private async Task<IReadOnlyList<FinalSettlementClearingRow>> CloseOutstandingCoreAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction tx, Guid employeeId,
        DateOnly settleDate, Guid userId, CancellationToken ct)
    {
        var advances = await QueryOutstandingAdvancesAsync(connection, tx, employeeId, ct);
        var penalties = await QueryOutstandingPenaltiesAsync(connection, tx, employeeId, ct);
        if (advances.Count == 0 && penalties.Count == 0)
            return Array.Empty<FinalSettlementClearingRow>();

        // الحساب المقابل (المدين عند ترحيل القيد لاحقاً): خصومات المرتب المستحقة ثم المستحق العام.
        var offsetAccount = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT account_id FROM posting_defaults
            WHERE account_id IS NOT NULL
              AND setting_key IN ('payroll_deductions_payable', 'payroll_payable')
            ORDER BY CASE setting_key WHEN 'payroll_deductions_payable' THEN 0 ELSE 1 END
            LIMIT 1
            """, transaction: tx, cancellationToken: ct));
        if (offsetAccount is null || offsetAccount == Guid.Empty)
            throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                {
                    ["key"] = PostingKeys.PayrollDeductionsPayable, ["module"] = "payroll"
                });

        var created = new List<FinalSettlementClearingRow>();
        foreach (var advance in advances)
        {
            var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
                SELECT next_document_number('EMP_ADV_SETTLE'::varchar, @branchId::uuid,
                                            @date::date, 'ADS'::varchar, 6::smallint)
                """, new { branchId = advance.BranchId, date = settleDate }, tx,
                cancellationToken: ct));
            var rowId = Guid.CreateVersion7();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_advance_settlements
                    (id, doc_no, branch_id, employee_id, advance_id, source_line_id,
                     installment_id, settle_date, amount, method, treasury_id,
                     offset_account_id, credit_account_id, payroll_run_id, payroll_item_id,
                     journal_entry_id, notes, created_by, origin)
                VALUES (@id, @docNo, @branchId, @employeeId, @advanceId, NULL, NULL,
                        @date, @amount, 'payroll', NULL, @offset, @credit,
                        NULL, NULL, NULL, @notes, @userId, 'engine')
                """, new
            {
                id = rowId, docNo, branchId = advance.BranchId,
                employeeId, advanceId = advance.AdvanceId, date = settleDate,
                amount = advance.RemainingAmount, offset = offsetAccount.Value,
                credit = advance.ChargeAccountId, notes = "تسوية نهائية لنهاية الخدمة",
                userId
            }, tx, cancellationToken: ct));
            created.Add(new FinalSettlementClearingRow(rowId, advance.BranchId,
                advance.RemainingAmount, advance.ChargeAccountId, settleDate.ToDateTime(TimeOnly.MinValue), docNo));
        }

        foreach (var penalty in penalties)
        {
            // جزاء بلا سطر قيد لا يمكن تصفيره بتسوية (المتبقي يُحسب على source_line_id) —
            // يُترك كما هو؛ وهذا للصفوف القديمة فقط: الجزاء الجديد بلا سطر مرفوض
            // عند الإنشاء بتريجر 0257، والقديم NULL يُراجَع عبر سكربت الفحص الحي.
            if (penalty.SourceLineId is null) continue;
            var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
                SELECT next_document_number('EMP_ADV_SETTLE'::varchar, @branchId::uuid,
                                            @date::date, 'ADS'::varchar, 6::smallint)
                """, new { branchId = penalty.BranchId, date = settleDate }, tx,
                cancellationToken: ct));
            var rowId = Guid.CreateVersion7();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_advance_settlements
                    (id, doc_no, branch_id, employee_id, advance_id, source_line_id,
                     installment_id, settle_date, amount, method, treasury_id,
                     offset_account_id, credit_account_id, payroll_run_id, payroll_item_id,
                     journal_entry_id, notes, created_by, origin)
                VALUES (@id, @docNo, @branchId, @employeeId, NULL, @sourceLineId, NULL,
                        @date, @amount, 'payroll', NULL, @offset, @credit,
                        NULL, NULL, NULL, @notes, @userId, 'engine')
                """, new
            {
                id = rowId, docNo, branchId = penalty.BranchId,
                employeeId, sourceLineId = penalty.SourceLineId.Value, date = settleDate,
                amount = penalty.RemainingAmount, offset = offsetAccount.Value,
                credit = penalty.DebitAccountId, notes = "تسوية نهائية لنهاية الخدمة",
                userId
            }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE employee_penalty_installments
                SET paid_amount = amount, status = 'paid'
                WHERE penalty_id = @penaltyId AND superseded_at IS NULL AND status <> 'paid'
                """, new { penaltyId = penalty.PenaltyId }, tx, cancellationToken: ct));
            created.Add(new FinalSettlementClearingRow(rowId, penalty.BranchId,
                penalty.RemainingAmount, penalty.DebitAccountId, settleDate.ToDateTime(TimeOnly.MinValue), docNo));
        }

        return created;
    }
}
