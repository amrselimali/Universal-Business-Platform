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
    /// ترحيل قيد تصفية التسوية النهائية (البند 5): صفوف التصفير التي أنشأها
    /// <c>CloseOutstandingForFinalSettlementAsync</c> تُرحَّل قيودها هنا بدل
    /// <c>journal_entry_id = NULL</c> — قيد واحد لكل فرع: مدين حساب الخصومات
    /// المستحقة / دائن حساب السلفة أو الجزاء (نفس نمط قيد تسويات «ضمن المرتب»
    /// في <c>PostPendingPayrollSettlementsAsync</c>، لكن بمحدد التسوية لا بمحدد
    /// الدورة — صفوف التسوية النهائية <c>payroll_run_id = NULL</c> فلا يطالها
    /// مسار الدورة إطلاقاً). القيد يُرحَّل فوراً (لا يمس نقدية شفت).
    /// مصدر كل قيد حتمي لزوج (التسوية، الفرع) (طفيفة 1)، وتُعاد معرّفات كل
    /// القيود المنشأة لا الأول فقط.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> PostFinalSettlementClearingAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid settlementId,
        IReadOnlyList<FinalSettlementClearingRow> rows, Guid offsetAccountId, Guid userId,
        CancellationToken ct = default)
    {
        if (rows.Count == 0) return Array.Empty<Guid>();
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'general' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var created = new List<Guid>();
        // قيد واحد لكل فرع (القيد يحمل فرعاً واحداً) — غالباً فرع واحد أصلاً.
        // مصدر كل قيد حتمي لزوج (التسوية، الفرع) (طفيفة 1): تسوية بسلف قائمة
        // في فرعين كانت تصطدم بالفهرس الفريد بمصدر واحد؛ وتُعاد القائمة كاملة
        // للمستدعي ليحفظ كل القيود لا الأول فقط (الحفظ في PayrollSettlementService
        // — ملف مجموعة أخرى — ما زال يأخذ [0]؛ انظر التقرير).
        foreach (var group in rows.GroupBy(r => r.BranchId))
        {
            var total = group.Sum(r => r.Amount);
            if (total <= 0) continue;
            var entryId = Guid.CreateVersion7();
            var reference = $"PAYROLL-STL-CLR-{settlementId:N}";
            var description = "تصفية سلف وجزاءات قائمة عند التسوية النهائية";
            var sourceId = await NextClearingSourceIdAsync(connection, tx, settlementId,
                group.Key, ct);
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entries
                    (id, journal_id, branch_id, entry_date, reference, description, status,
                     source_type, source_id, total_debit, total_credit, created_by)
                VALUES (@entryId, @journalId, @branchId, @date, @reference, @description, 'draft',
                        'employee_advance_settlement', @sourceId, @amount, @amount, @userId)
                """, new
            {
                entryId, journalId, branchId = group.Key, date = group.First().SettleDate,
                reference, description, sourceId, amount = total, userId
            }, tx, cancellationToken: ct));

            var lines = new List<object>();
            var lineNo = 0;
            lines.Add(new
            {
                id = Guid.CreateVersion7(), entryId, lineNo = ++lineNo,
                accountId = offsetAccountId, description, debit = total, credit = 0m,
                branchId = group.Key, date = group.First().SettleDate
            });
            foreach (var credit in group.GroupBy(r => r.CreditAccountId))
                lines.Add(new
                {
                    id = Guid.CreateVersion7(), entryId, lineNo = ++lineNo,
                    accountId = credit.Key, description, debit = 0m,
                    credit = credit.Sum(r => r.Amount),
                    branchId = group.Key, date = group.First().SettleDate
                });
            foreach (var line in lines)
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO journal_entry_lines
                        (id, entry_id, line_no, account_id, description, debit, credit,
                         branch_id, entry_date)
                    VALUES (@id, @entryId, @lineNo, @accountId, @description, @debit, @credit,
                            @branchId, @date)
                    """, line, tx, cancellationToken: ct));

            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_gl_post_entry(@entryId, @userId)",
                new { entryId, userId }, tx, cancellationToken: ct));

            foreach (var row in group)
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE employee_advance_settlements SET journal_entry_id = @entryId
                    WHERE id = @settlementRowId
                    """, new { entryId, settlementRowId = row.SettlementRowId }, tx,
                    cancellationToken: ct));
            created.Add(entryId);
        }
        return created;
    }

    /// <summary>تحديد الحساب المقابل (المدين) حسب طريقة التسوية: خزينة/حساب/خصومات المرتب.</summary>
    private static async Task<(Guid OffsetAccountId, Guid? TreasuryId)> ResolveOffsetAccountAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction tx,
        EmployeeAdvanceSettlementInput input, Guid branchId, CancellationToken ct)
    {
        switch (input.Method)
        {
            case EmployeeAdvanceSettlementMethods.Cash:
            {
                if (input.TreasuryId is not { } treasuryId || treasuryId == Guid.Empty)
                    throw new ValidationAppException("validation.required_fields");
                var methodId = await OperatingExpenseRepository.DefaultMethodIdAsync(connection,
                    tx, treasuryId, ct);
                var treasury = await connection.QuerySingleOrDefaultAsync<(Guid AccountId,
                    Guid? ClearingAccountId, Guid BranchId, bool IsCompanyWide, bool Linked)>(new CommandDefinition("""
                    SELECT t.account_id AS AccountId, m.clearing_account_id AS ClearingAccountId,
                           t.branch_id AS BranchId, t.is_company_wide AS IsCompanyWide,
                           EXISTS (SELECT 1 FROM treasury_branches tb
                                   WHERE tb.treasury_id = t.id
                                     AND tb.branch_id = @branchId) AS Linked
                    FROM treasuries t
                    LEFT JOIN treasury_methods m ON m.id = @methodId AND m.treasury_id = t.id
                    WHERE t.id = @treasuryId AND t.is_active
                    """, new { treasuryId, methodId, branchId }, tx, cancellationToken: ct));
                if (treasury.AccountId == Guid.Empty)
                    throw new ValidationAppException("validation.treasury_not_found");
                if (!treasury.IsCompanyWide && treasury.BranchId != branchId && !treasury.Linked)
                    throw new ValidationAppException("validation.treasury_branch_mismatch");
                var cashAccount = treasury.ClearingAccountId ?? treasury.AccountId;
                return (await RequirePartyFreeAccountAsync(connection, tx, cashAccount, ct), treasuryId);
            }
            case EmployeeAdvanceSettlementMethods.Account:
            {
                if (input.OffsetAccountId is not { } requestedOffset || requestedOffset == Guid.Empty)
                    throw new ValidationAppException("validation.required_fields");
                return (await RequirePartyFreeAccountAsync(connection, tx, requestedOffset, ct), null);
            }
            // لا فرع Payroll هنا: طريقة «ضمن المرتب» يحلّها المتصل من حساب
            // البند (حلّ حيّ عند غياب المخزّن) ولا تصل إلى هذا المحوّل أبداً.
            default:
                throw new ValidationAppException("validation.required_fields");
        }
    }

    /// <summary>
    /// الحساب المقابل لا يجب أن يكون حساب أطراف (مدينون/دائنون) لأن قيد التسوية بلا طرف،
    /// وفهرس الترحيل يرفض ذلك برسالة PARTY_REQUIRED — 0226.
    /// </summary>
    private static async Task<Guid> RequirePartyFreeAccountAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction tx, Guid accountId, CancellationToken ct)
    {
        var type = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT account_type FROM accounts WHERE id = @accountId", new { accountId }, tx,
            cancellationToken: ct));
        if (type is "liability_payable" or "asset_receivable")
            throw new ValidationAppException("validation.offset_account_party_required");
        return accountId;
    }

    public async Task<IReadOnlyList<EmployeeAdvanceInstallment>> CreatePlanAsync(
        EmployeeAdvancePlanInput input, Guid userId, CancellationToken ct = default)
    {
        if (input.Count is < 1 or > 120)
            throw new ValidationAppException("validation.required_fields");
        if (input.EveryMonths is < 1 or > 12)
            throw new ValidationAppException("validation.required_fields");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var plan = await CreatePlanCoreAsync(connection, tx, input, userId, ct);
        await tx.CommitAsync(ct);
        return plan;
    }

    /// <summary>
    /// نواة إنشاء خطة التقسيط داخل اتصال/معاملة خارجية — تُعاد استخدامها من
    /// <c>ApproveAndDisburseAsync</c> لتوليد الخطة التلقائية عند الصرف (البند 9)
    /// في نفس معاملة الصرف، بلا نسخ للمنطق.
    /// </summary>
    private static async Task<IReadOnlyList<EmployeeAdvanceInstallment>> CreatePlanCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, EmployeeAdvancePlanInput input,
        Guid userId, CancellationToken ct)
    {
        var advance = await connection.QuerySingleOrDefaultAsync<(Guid EmployeeId, decimal Amount,
            decimal Paid, string Status)>(new CommandDefinition("""
            SELECT a.employee_id AS EmployeeId, a.amount AS Amount,
                   COALESCE((SELECT SUM(s.amount) FROM employee_advance_settlements s
                             WHERE s.advance_id = a.id), 0) AS Paid,
                   a.status AS Status
            FROM employee_advances a
            WHERE a.id = @advanceId
            """, new { advanceId = input.AdvanceId }, tx, cancellationToken: ct));
        if (advance.EmployeeId == Guid.Empty)
            throw new ValidationAppException("validation.advance_not_found");
        // الخطة لا تُبنى إلا على سلفة مصروفة — مسودة بلا قيد لا تُقسَّط (البند 8).
        if (advance.Status != "posted")
            throw new ValidationAppException("validation.advance_not_posted");

        var remaining = advance.Amount - advance.Paid;
        if (remaining <= 0)
            throw new ValidationAppException("validation.advance_already_settled");

        // لا يُعاد بناء خطة بدأ سدادها (حفاظًا على تاريخ التحصيل).
        var started = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*)::int FROM employee_advance_installments
            WHERE advance_id = @advanceId AND superseded_at IS NULL AND paid_amount > 0
            """, new { advanceId = input.AdvanceId }, tx, cancellationToken: ct));
        if (started > 0)
            throw new ValidationAppException("validation.advance_plan_locked");

        var total = input.TotalAmount is { } requested && requested > 0
            ? decimal.Round(requested, 4)
            : remaining;
        if (total > remaining + 0.005m)
            throw new ValidationAppException("validation.advance_over_settle");

        // إحلال لا حذف: الأقساط القديمة تبقى للسجل بعلامة superseded_at — الإصلاح 1.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advance_installments SET superseded_at = now()
            WHERE advance_id = @advanceId AND superseded_at IS NULL
            """, new { advanceId = input.AdvanceId }, tx, cancellationToken: ct));

        var per = decimal.Round(total / input.Count, 2, MidpointRounding.AwayFromZero);
        var plan = new List<EmployeeAdvanceInstallment>(input.Count);
        for (var index = 1; index <= input.Count; index++)
        {
            var amount = index == input.Count ? total - per * (input.Count - 1) : per;
            if (amount <= 0) continue;
            plan.Add(new EmployeeAdvanceInstallment
            {
                Id = Guid.CreateVersion7(),
                AdvanceId = input.AdvanceId,
                No = index,
                DueDate = input.FirstDueDate.Date.AddMonths((index - 1) * input.EveryMonths),
                Amount = amount
            });
        }

        foreach (var installment in plan)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_advance_installments (id, advance_id, no, due_date, amount)
                VALUES (@Id, @AdvanceId, @No, @DueDate, @Amount)
                """, installment, tx, cancellationToken: ct));

        return plan;
    }

}
