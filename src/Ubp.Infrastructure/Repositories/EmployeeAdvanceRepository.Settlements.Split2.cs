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
    /// معرّف مصدر قيد تصفية التسوية النهائية (طفيفة 1): حتمي لكل (تسوية، فرع) —
    /// MD5(معرّف التسوية + معرّف الفرع) — فتسوية موظف بسلف قائمة في فرعين
    /// تنشئ قيدين بمصدرين مختلفين بدل اصطدامها بالفهرس الفريد، ويتعاقب
    /// الاشتقاق مع القيود المعكوسة السابقة على نمط تسويات «ضمن المرتب».
    /// </summary>
    private static async Task<Guid> NextClearingSourceIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid settlementId, Guid branchId, CancellationToken ct)
    {
        var seed = new byte[32];
        settlementId.ToByteArray().CopyTo(seed, 0);
        branchId.ToByteArray().CopyTo(seed, 16);
        var baseSourceId = new Guid(MD5.HashData(seed));
        var sourceId = baseSourceId;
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
            baseSourceId.ToByteArray().CopyTo(bytes, 0);
            reversedId.Value.ToByteArray().CopyTo(bytes, 16);
            sourceId = new Guid(MD5.HashData(bytes));
        }
    }

    /// <summary>
    /// ترحيل المرتب: إنشاء وترحيل قيود تسويات «ضمن المرتب» لهذه الدورة — **لا قيد قبل الترحيل**.
    /// القيد يتبع طبيعة **بند المرتب**: خصم ⇒ مدين حساب البند / دائن حساب الموظف،
    /// إضافة ⇒ مدين حساب الموظف / دائن حساب البند — 0236.
    /// مصدر الحقيقة الواحد لحساب التسوية (الحرجة §1، البند ج): قيد الاستحقاق يقيّد
    /// الخصومات دائناً على حساب الإعدادات <c>payroll_deductions_payable</c>، فقيد
    /// التصفية للخصم يُحلّ مدينه وقت الترحيل من <c>posting_defaults</c> نفسه لا من
    /// حساب البند المخزّن وقت البذر/الإنشاء — فلا ينجرف الرصيد بين حسابين إن غُيّر
    /// الإعداد لاحقاً، ويُحدَّث <c>offset_account_id</c> المخزّن على الصف بالحساب
    /// المرحّل فعلاً. حساب بند الخصم المخزّن بلا قيمة لا يوقف الترحيل بعد الآن
    /// (فخ 0260 — الحل الحي ب): يُحلّ حياً من الافتراضيات ويُشفى مخزنه؛ أما
    /// بنود الإضافة فيبقى حسابها مطلوباً غير NULL لأنه الطرف المقابل في قيدها
    /// (لا سطر مستقل لها في قيد الاستحقاق) — تسوية بند إضافة بلا حساب فشل
    /// صريح لا استبعاد صامت (الحرجة §1، البند ب).
    /// </summary>
    public async Task<int> PostPendingPayrollSettlementsAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid payrollRunId, Guid userId, CancellationToken ct = default)
    {
        var rows = (await connection.QueryAsync<(Guid SettlementId, Guid BranchId,
            decimal Amount, DateTime SettleDate, string? DocNo, Guid CreditAccountId,
            Guid? ItemAccountId, string Nature, string ItemCode, Guid ItemId)>(new CommandDefinition("""
                SELECT s.id AS SettlementId, s.branch_id AS BranchId, s.amount AS Amount,
                       s.settle_date AS SettleDate, s.doc_no AS DocNo,
                       s.credit_account_id AS CreditAccountId,
                       pi.account_id AS ItemAccountId, pi.nature AS Nature,
                       pi.code AS ItemCode, pi.id AS ItemId
                FROM employee_advance_settlements s
                JOIN payroll_items pi ON pi.id = s.payroll_item_id
                WHERE s.payroll_run_id = @payrollRunId AND s.journal_entry_id IS NULL
                ORDER BY s.created_at
                FOR UPDATE OF s
                """, new { payrollRunId }, tx, cancellationToken: ct))).ToList();

        // حساب الخصومات المستحقة الحي من الإعدادات — مصدر الحقيقة الواحد مع قيد
        // الاستحقاق؛ يُحلّ مرة واحدة لأنه ثابت داخل ترحيل الدورة الواحدة.
        // يُحلّ قبل فحص الحسابات أدناه لأن فحص الخصم يعتمد عليه (فخ 0260).
        Guid? deductionsPayable = null;
        if (rows.Any(r => string.Equals(r.Nature, PayrollItemNatures.Deduction,
                StringComparison.OrdinalIgnoreCase)))
        {
            deductionsPayable = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                SELECT account_id FROM posting_defaults
                WHERE setting_key = 'payroll_deductions_payable' AND account_id IS NOT NULL
                """, transaction: tx, cancellationToken: ct));
            if (deductionsPayable is null)
                throw new ValidationAppException("validation.posting_account_missing",
                    new Dictionary<string, string>
                    {
                        ["key"] = PostingKeys.PayrollDeductionsPayable, ["module"] = "payroll"
                    });
        }

        // بند بلا حساب مخزّن: الخصم يُشفى حياً من حساب الخصومات المستحقة (فخ 0260 —
        // قيد التصفية نفسه لا يستخدم حساب البند إطلاقاً)؛ أما بند الإضافة بلا حساب
        // ففشل صريح يوقف ترحيل الدورة كلها بدل استبعادها بصمت وبقاء رصيدها مستحقاً.
        foreach (var row in rows.Where(r => r.ItemAccountId is null))
        {
            if (string.Equals(row.Nature, PayrollItemNatures.Deduction,
                    StringComparison.OrdinalIgnoreCase))
                await HealItemAccountAsync(connection, tx, row.ItemId, deductionsPayable!.Value, ct);
            else
                throw new ValidationAppException("validation.payroll_item_account_missing",
                    new Dictionary<string, string>
                    {
                        ["item"] = row.ItemCode, ["module"] = "payroll"
                    });
        }

        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'general' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var count = 0;
        foreach (var row in rows)
        {
            // إعادة الترحيل بعد العكس (إصلاح أ): القيد الأصلي باقٍ بحالته posted
            // رغم is_reversed=true فيبقى في الفهرس الفريد، فإعادة إنشاء قيد بنفس
            // source_id (= معرّف صف التسوية) تصطدم به. يُشتق source_id جديد حتمياً
            // من القيد المعكوس السابق، ويتعاقب الاشتقاق مع كل إعادة فتح.
            var sourceId = await NextSettlementSourceIdAsync(connection, tx, row.SettlementId, ct);
            var entryId = Guid.CreateVersion7();
            var description = $"تسوية سلفة موظف ضمن المرتب {row.DocNo}";
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entries
                    (id, journal_id, branch_id, entry_date, reference, description, status,
                     source_type, source_id, total_debit, total_credit, created_by)
                VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                        'employee_advance_settlement', @sourceId, @amount, @amount, @userId)
                """, new { entryId, journalId, branchId = row.BranchId, date = row.SettleDate,
                    docNo = row.DocNo, description, sourceId,
                    amount = row.Amount, userId }, tx, cancellationToken: ct));

            var deduction = string.Equals(row.Nature, PayrollItemNatures.Deduction,
                StringComparison.OrdinalIgnoreCase);
            // الخصم: المدين حساب الخصومات المستحقة الحي من الإعدادات (مصدر الحقيقة
            // الواحد مع قيد الاستحقاق) لا حساب البند المخزّن. الإضافة: الدائن حساب
            // البند كما قبل (لا سطر مستقل لها في قيد الاستحقاق).
            var debit = deduction ? deductionsPayable!.Value : row.CreditAccountId;
            var credit = deduction ? row.CreditAccountId : row.ItemAccountId!.Value;
            // الطرف المقابل المرحّل فعلاً: للخصم الحساب الحي، وللإضافة حساب البند.
            var postedOffset = deduction ? deductionsPayable!.Value : row.ItemAccountId!.Value;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entry_lines
                    (id, entry_id, line_no, account_id, description, debit, credit, branch_id,
                     entry_date)
                VALUES (@id1, @entryId, 1, @debit, @description, @amount, 0, @branchId, @date),
                       (@id2, @entryId, 2, @credit, @description, 0, @amount, @branchId, @date)
                """, new { id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
                    debit, credit, description, amount = row.Amount, branchId = row.BranchId,
                    date = row.SettleDate }, tx, cancellationToken: ct));

            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
                cancellationToken: ct));
            // يُحفظ الحساب المرحّل فعلاً على الصف مع القيد، فيطابق الصف قيده دائماً.
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE employee_advance_settlements
                SET journal_entry_id = @entryId, offset_account_id = @offsetAccount
                WHERE id = @settlementId
                """, new { entryId, offsetAccount = postedOffset, settlementId = row.SettlementId }, tx,
                cancellationToken: ct));
            count++;
        }

        // ترحيل أي قيود مسودة سابقة لنفس الدورة (توافق مع الإصدار السابق) — 0235/0236.
        var drafts = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT s.journal_entry_id
            FROM employee_advance_settlements s
            JOIN journal_entries je ON je.id = s.journal_entry_id
            WHERE s.payroll_run_id = @payrollRunId AND je.status = 'draft'
            FOR UPDATE OF s
            """, new { payrollRunId }, tx, cancellationToken: ct))).ToList();
        foreach (var draft in drafts)
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_gl_post_entry(@id, @userId)", new { id = draft, userId }, tx,
                cancellationToken: ct));

        return count;
    }

    /// <summary>
    /// صفوف تسويات الدورة ذات القيد المرحّل — تسويات «ضمن المرتب» وصفوف استهلاك المحرك
    /// (origin='engine') كلها صفوف في employee_advance_settlements بمحدد الدورة، فتُسرد
    /// معاً وتُعكس قيودها بنفس الطريقة عند إعادة الفتح (البند 2). صفوف التسوية النهائية
    /// (payroll_run_id = NULL) لا تطالها.
    /// </summary>
    public async Task<IReadOnlyList<PayrollSettlementEntryRef>>
        ListPostedPayrollSettlementEntriesAsync(NpgsqlConnection connection,
            NpgsqlTransaction? tx, Guid payrollRunId, CancellationToken ct = default) =>
        (await connection.QueryAsync<PayrollSettlementEntryRef>(new CommandDefinition("""
            SELECT s.id AS SettlementId, s.journal_entry_id AS JournalEntryId,
                   s.branch_id AS BranchId, je.status AS EntryStatus,
                   je.is_reversed AS IsReversed
            FROM employee_advance_settlements s
            JOIN journal_entries je ON je.id = s.journal_entry_id
            WHERE s.payroll_run_id = @payrollRunId AND s.journal_entry_id IS NOT NULL
            ORDER BY s.created_at
            """, new { payrollRunId }, tx, cancellationToken: ct))).ToList();

    public async Task ClearSettlementJournalAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid settlementId, CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advance_settlements SET journal_entry_id = NULL
            WHERE id = @settlementId AND journal_entry_id IS NOT NULL
            """, new { settlementId }, tx, cancellationToken: ct));

}
