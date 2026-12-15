using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من EmployeeAdvanceRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>
    /// إنشاء خطة تقسيط لجزاء — موازٍ لـ CreatePlanAsync حرفياً (الإصلاح 1، البند 10):
    /// تحقق، المتبقي من الجزاء، قفل الخطة، إحلال لا حذف، أقساط متساوية.
    /// </summary>
    public async Task<IReadOnlyList<EmployeePenaltyInstallment>> CreatePenaltyPlanAsync(
        PenaltyPlanInput input, Guid userId, CancellationToken ct = default)
    {
        if (input.Count is < 1 or > 120)
            throw new ValidationAppException("validation.required_fields");
        if (input.EveryMonths is < 1 or > 12)
            throw new ValidationAppException("validation.required_fields");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // PenaltyId فارغ يُحلّ من SourceLineId (صف الجزاء يُحلّ عبر سطر قيده).
        Guid penaltyId;
        if (input.PenaltyId != Guid.Empty)
        {
            penaltyId = input.PenaltyId;
        }
        else if (input.SourceLineId is { } lineId && lineId != Guid.Empty)
        {
            penaltyId = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
                SELECT id FROM employee_penalties WHERE source_line_id = @lineId
                """, new { lineId }, tx, cancellationToken: ct));
        }
        else
        {
            throw new ValidationAppException("validation.required_fields");
        }

        var penalty = await connection.QuerySingleOrDefaultAsync<(Guid EmployeeId, decimal Amount,
            decimal Settled)>(new CommandDefinition("""
            SELECT p.employee_id AS EmployeeId, p.amount AS Amount,
                   COALESCE((SELECT SUM(s.amount) FROM employee_advance_settlements s
                             WHERE s.source_line_id = p.source_line_id), 0) AS Settled
            FROM employee_penalties p
            WHERE p.id = @penaltyId
            """, new { penaltyId }, tx, cancellationToken: ct));
        if (penalty.EmployeeId == Guid.Empty)
            throw new ValidationAppException("validation.penalty_not_found");

        var remaining = penalty.Amount - penalty.Settled;
        if (remaining <= 0)
            throw new ValidationAppException("validation.penalty_already_settled");

        // لا يُعاد بناء خطة بدأ سدادها (حفاظًا على تاريخ التحصيل).
        var started = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*)::int FROM employee_penalty_installments
            WHERE penalty_id = @penaltyId AND superseded_at IS NULL AND paid_amount > 0
            """, new { penaltyId }, tx, cancellationToken: ct));
        if (started > 0)
            throw new ValidationAppException("validation.penalty_plan_locked");

        var total = input.TotalAmount is { } requested && requested > 0
            ? decimal.Round(requested, 4)
            : remaining;
        if (total > remaining + 0.005m)
            throw new ValidationAppException("validation.penalty_over_settle");

        // إحلال لا حذف: الأقساط القديمة تبقى للسجل بعلامة superseded_at.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_penalty_installments SET superseded_at = now()
            WHERE penalty_id = @penaltyId AND superseded_at IS NULL
            """, new { penaltyId }, tx, cancellationToken: ct));

        var per = decimal.Round(total / input.Count, 2, MidpointRounding.AwayFromZero);
        var plan = new List<EmployeePenaltyInstallment>(input.Count);
        for (var index = 1; index <= input.Count; index++)
        {
            var amount = index == input.Count ? total - per * (input.Count - 1) : per;
            if (amount <= 0) continue;
            plan.Add(new EmployeePenaltyInstallment
            {
                Id = Guid.CreateVersion7(),
                PenaltyId = penaltyId,
                No = index,
                DueDate = input.FirstDueDate.Date.AddMonths((index - 1) * input.EveryMonths),
                Amount = amount
            });
        }

        foreach (var installment in plan)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_penalty_installments (id, penalty_id, no, due_date, amount)
                VALUES (@Id, @PenaltyId, @No, @DueDate, @Amount)
                """, installment, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return plan;
    }

    /// <summary>
    /// الحساب الحي لبنود خصم المرتبات من posting_defaults — مصدر الحقيقة الواحد مع قيد الاستحقاق.
    /// أكواد البنود القابلة للحل الحي: <c>PayrollLiveDeductionItemCodes</c>.
    /// </summary>
    private static async Task<Guid?> ResolveLiveDeductionAccountAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT COALESCE(
                (SELECT account_id FROM posting_defaults
                 WHERE setting_key = 'payroll_deductions_payable' AND account_id IS NOT NULL),
                (SELECT account_id FROM posting_defaults
                 WHERE setting_key = 'payroll_payable' AND account_id IS NOT NULL))
            """, tx, cancellationToken: ct));

    /// <summary>شفاء الحساب المخزّن لبند: يملأ NULL فقط — ربط يدوي مقصود لا يُمسّ.</summary>
    private static async Task HealItemAccountAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid itemId, Guid accountId, CancellationToken ct) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_items SET account_id = @accountId
            WHERE id = @itemId AND account_id IS NULL
            """, new { itemId, accountId }, tx, cancellationToken: ct));

    /// <summary>
    /// استهلاك المحرك (الإصلاح 1، البندان 2 و8): لكل قسط سلفة وجزاء مخصوم فعلاً في الدورة،
    /// صف تسوية origin='engine' بصيغة upsert على المفتاح الطبيعي (دورة، قسط) أو
    /// (دورة، سطر) للجزاء بلا خطة — الصف الموجود يُحدَّث في مكانه (نفس id) مع تعديل
    /// paid_amount بالفرق فقط، والجديد يُدرج، ولا يُحذف صف. القيد يُرحَّل مع ترحيل
    /// الدورة عبر PostPendingPayrollSettlementsAsync (journal_entry_id = NULL هنا).
    /// الاستهلاك مغطّى بالمبلغ المخصوم فعلاً في نتيجة الدورة (فلا استهلاك بلا خصم).
    /// حساب بند مفقود مع خصم فعلي: يُحلّ حياً من posting_defaults (فخ 0260 — ب)
    /// ويُشفى المخزّن؛ والفشل الصريح (الحرجة §1) يبقى فقط عند غياب الافتراضيات
    /// نفسها — الاستثناء يتحول في حساب الدورة إلى ملاحظة مانعة والدورة
    /// needs_correction، فيُضبط الحساب من شاشة البنود ثم تُعاد الدورة.
    /// </summary>
    public async Task<int> ConsumePayrollDeductionsAsync(PayrollEngineConsumptionInput input,
        Guid? userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // الحل الحي (ب): حساب البند المخزّن قد يكون NULL (بذر 0239/0240 بلا
        // افتراضيات) — يُحلّ حياً من posting_defaults بنفس ترتيب COALESCE في
        // الميجريشنات، ويُشفى المخزّن؛ والرفض الصريح يبقى فقط عند غياب الافتراضيات.
        var loanAccount = input.LoanItemAccountId;
        if (input.LoanDeducted > 0 && loanAccount is null)
        {
            loanAccount = await ResolveLiveDeductionAccountAsync(connection, tx, ct);
            if (loanAccount is null)
                throw new ValidationAppException("validation.payroll_item_account_missing",
                    new Dictionary<string, string>
                    {
                        ["item"] = "LOAN_DEDUCTION", ["module"] = "payroll"
                    });
            if (input.LoanItemId is { } loanItemId)
                await HealItemAccountAsync(connection, tx, loanItemId, loanAccount.Value, ct);
        }
        var penaltyAccount = input.PenaltyItemAccountId;
        if (input.PenaltyDeducted > 0 && penaltyAccount is null)
        {
            penaltyAccount = await ResolveLiveDeductionAccountAsync(connection, tx, ct);
            if (penaltyAccount is null)
                throw new ValidationAppException("validation.payroll_item_account_missing",
                    new Dictionary<string, string>
                    {
                        ["item"] = "PENALTY_DEDUCTION", ["module"] = "payroll"
                    });
            if (input.PenaltyItemId is { } penaltyItemId)
                await HealItemAccountAsync(connection, tx, penaltyItemId, penaltyAccount.Value, ct);
        }

        var loanBudget = input.LoanDeducted;
        var penaltyBudget = input.PenaltyDeducted;
        var sessionBudget = input.SessionDeducted;
        if ((input.AdvanceInstallments.Count == 0 || loanBudget <= 0)
            && (input.Penalties.Count == 0 || penaltyBudget <= 0)
            && ((input.EmployeeSessions?.Count ?? 0) == 0 || sessionBudget <= 0))
        {
            await tx.CommitAsync(ct);
            return 0;
        }

        var touched = 0;

        foreach (var installment in input.AdvanceInstallments)
        {
            var take = Math.Min(installment.DueAmount, loanBudget);
            if (take <= 0) continue;
            loanBudget -= take;
            touched += await UpsertEngineConsumptionAsync(connection, tx, input, userId,
                advanceId: installment.AdvanceId, sourceLineId: null,
                installmentId: installment.InstallmentId, amount: take,
                branchId: installment.BranchId, creditAccountId: installment.ChargeAccountId,
                payrollItemId: input.LoanItemId, offsetAccountId: loanAccount!.Value,
                ct);
        }

        foreach (var penalty in input.Penalties)
        {
            var take = Math.Min(penalty.DueAmount, penaltyBudget);
            if (take <= 0) continue;
            penaltyBudget -= take;
            touched += await UpsertEngineConsumptionAsync(connection, tx, input, userId,
                advanceId: null, sourceLineId: penalty.SourceLineId,
                installmentId: penalty.InstallmentId, amount: take,
                branchId: penalty.BranchId, creditAccountId: penalty.DebitAccountId,
                payrollItemId: input.PenaltyItemId, offsetAccountId: penaltyAccount!.Value,
                ct);
        }

        touched += await ConsumeEmployeeSessionsAsync(connection, tx, input, userId,
            sessionBudget, ct);

        await tx.CommitAsync(ct);
        return touched;
    }

    /// <summary>
    /// upsert صف استهلاك واحد + تعديل paid_amount لقسطه بالفرق فقط. يُرجع 1 إن كُتب صف.
    /// </summary>
    private static async Task<int> UpsertEngineConsumptionAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction tx, PayrollEngineConsumptionInput input, Guid? userId,
        Guid? advanceId, Guid? sourceLineId, Guid? installmentId, decimal amount,
        Guid branchId, Guid creditAccountId, Guid? payrollItemId, Guid offsetAccountId,
        CancellationToken ct, Guid? employeeSessionId = null)
    {
        var existing = employeeSessionId is { } sessionId
            ? await connection.QuerySingleOrDefaultAsync<(Guid Id, decimal Amount)>(
                new CommandDefinition("""
                    SELECT id AS Id, amount AS Amount FROM employee_advance_settlements
                    WHERE payroll_run_id = @runId AND origin = 'engine'
                      AND employee_session_id = @sessionId
                    """, new { runId = input.PayrollRunId, sessionId }, tx,
                    cancellationToken: ct))
            : installmentId is { } instId
            ? await connection.QuerySingleOrDefaultAsync<(Guid Id, decimal Amount)>(
                new CommandDefinition("""
                    SELECT id AS Id, amount AS Amount FROM employee_advance_settlements
                    WHERE payroll_run_id = @runId AND origin = 'engine'
                      AND installment_id = @instId
                    """, new { runId = input.PayrollRunId, instId }, tx, cancellationToken: ct))
            : await connection.QuerySingleOrDefaultAsync<(Guid Id, decimal Amount)>(
                new CommandDefinition("""
                    SELECT id AS Id, amount AS Amount FROM employee_advance_settlements
                    WHERE payroll_run_id = @runId AND origin = 'engine'
                      AND installment_id IS NULL AND source_line_id = @sourceLineId
                    """, new { runId = input.PayrollRunId, sourceLineId }, tx,
                    cancellationToken: ct));

        if (existing.Id != Guid.Empty)
        {
            var delta = amount - existing.Amount;
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE employee_advance_settlements SET amount = @amount
                WHERE id = @id
                """, new { amount, id = existing.Id }, tx, cancellationToken: ct));
            await ApplyInstallmentPaymentAsync(connection, tx, installmentId, delta, ct);
            return 1;
        }

        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EMP_ADV_SETTLE'::varchar, @branchId::uuid,
                                        @date::date, 'ADS'::varchar, 6::smallint)
            """, new { branchId, date = input.SettleDate }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_advance_settlements
                (id, doc_no, branch_id, employee_id, advance_id, source_line_id,
                 installment_id, settle_date, amount, method, treasury_id,
                 offset_account_id, credit_account_id, payroll_run_id, payroll_item_id,
                 journal_entry_id, notes, created_by, origin, employee_session_id)
            VALUES (@id, @docNo, @branchId, @employeeId, @advanceId, @sourceLineId,
                    @installmentId, @date, @amount, 'payroll', NULL, @offset, @credit,
                    @runId, @payrollItemId, NULL, @notes, @userId, 'engine', @employeeSessionId)
            """, new
        {
            id = Guid.CreateVersion7(), docNo, branchId, employeeId = input.EmployeeId,
            advanceId, sourceLineId, installmentId, date = input.SettleDate, amount,
            offset = offsetAccountId, credit = creditAccountId, runId = input.PayrollRunId,
            payrollItemId, notes = "خصم تلقائي من دورة المرتب", userId, employeeSessionId
        }, tx, cancellationToken: ct));
        await ApplyInstallmentPaymentAsync(connection, tx, installmentId, amount, ct);
        return 1;
    }

}
