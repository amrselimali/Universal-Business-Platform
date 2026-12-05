using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>صف سلفة للمطالبة الناشئة عن تسوية نهائية (البند 5، القرار 2).</summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>
    /// إنشاء صف سلفة للمطالبة بقيدها المحاسبي أولاً — نفس نمط إنشاء السلفة القائم
    /// (<c>CreateAndPostAsync</c>: القيد قبل دخول السايكل): مدين حساب السلفة
    /// الافتراضي / دائن <c>payroll_payable</c> — بلا خروج نقدي وبلا خزينة، فالمطالبة
    /// ذمة على الموظف تقابل المستحقات التي غطّت السلف/الجزاءات المصفّاة؛ ثم صف
    /// <c>employee_advances</c> بحالة 'posted' مرتبط بقيدها فيدخل قائمة السلف
    /// برصيد ظاهر (بلا أقساط فلا يخصمه <c>LOAN_DEDUCTION</c> — انظر التحصيل أدناه).
    /// التحصيل (المشكلة 11 — 0258): الصف بلا أقساط فلا يخصمه <c>LOAN_DEDUCTION</c>
    /// أبداً، والمنتهي مستبعد من الدورات؛ التحصيل يدوي ظاهر من شاشة السلف بزر
    /// «تسوية» نقداً عبر الخزينة (<c>SettleAsync</c> — قيد مدين الخزينة / دائن
    /// حساب السلفة + صف تسوية)، ورصيد المطالبات ظاهر في شاشة السلف بعلامة
    /// <c>is_settlement_claim</c> (0258).
    /// </summary>
    public async Task<Guid> CreateSettlementClaimAdvanceAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid employeeId, decimal amount,
        DateOnly docDate, Guid chargeAccountId, Guid payableAccountId, Guid userId,
        CancellationToken ct = default)
    {
        if (amount <= 0)
            throw new ValidationAppException("validation.advance_amount");

        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EMPLOYEE_ADVANCE'::varchar, @branchId::uuid,
                                        @date::date, 'ADV'::varchar, 6::smallint)
            """, new { branchId, date = docDate }, tx, cancellationToken: ct));

        var id = Guid.CreateVersion7();
        var entryId = Guid.CreateVersion7();
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'general' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var description = $"مطالبة تسوية نهائية {docNo}";
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    'employee_advance', @id, @amount, @amount, @userId)
            """, new { entryId, journalId, branchId, date = docDate, docNo, description,
                id, amount, userId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @charge, @description, @amount, 0, @branchId, @date),
                   (@id2, @entryId, 2, @credit, @description, 0, @amount, @branchId, @date)
            """, new { id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
                charge = chargeAccountId, credit = payableAccountId, description,
                amount, branchId, date = docDate }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)",
            new { entryId, userId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_advances
                (id, branch_id, doc_no, doc_date, employee_id, treasury_id, treasury_method_id,
                 charge_account_id, amount, status, journal_entry_id, notes, created_by,
                 posted_at, posted_by, is_settlement_claim)
            VALUES (@id, @branchId, @docNo, @date, @employeeId, NULL, NULL,
                    @charge, @amount, 'posted', @entryId, @notes, @userId, now(), @userId, true)
            """, new { id, branchId, docNo, date = docDate, employeeId,
                charge = chargeAccountId, amount, entryId,
                notes = "مطالبة على الموظف من تسوية نهائية — الفائض فوق المستحقات",
                userId }, tx, cancellationToken: ct));

        return id;
    }
}
