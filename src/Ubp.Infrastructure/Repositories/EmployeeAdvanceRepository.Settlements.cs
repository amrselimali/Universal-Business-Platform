using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>صف تسوية دورة مرتبات مع قيدها المرحّل وحالته — لعكس القيد عند إعادة الفتح (البند 2).</summary>
public sealed record PayrollSettlementEntryRef(
    Guid SettlementId,
    Guid JournalEntryId,
    Guid BranchId,
    string EntryStatus,
    bool IsReversed);

/// <summary>
/// شاشة سلف وقروض الموظفين: قائمة السلف مع المسدد/المتبقي، حركات التسوية، خطة الأقساط،
/// والتقاط التسجيلات الجديدة على الحسابات المربوطة بالموظفين — 0226.
/// </summary>
public sealed partial class EmployeeAdvanceRepository
{
    public async Task<IReadOnlyList<EmployeeAdvanceRow>> ListDetailedAsync(EmployeeAdvanceFilter filter,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<EmployeeAdvanceRow>(new CommandDefinition("""
            SELECT a.id AS Id, a.doc_no AS DocNo, a.doc_date AS DocDate, a.branch_id AS BranchId,
                   b.name_ar AS BranchName, a.employee_id AS EmployeeId, e.name_ar AS EmployeeName,
                   e.code AS EmployeeCode, a.charge_account_id AS ChargeAccountId,
                   acc.name_ar AS ChargeAccountName, a.amount AS Amount,
                   COALESCE(paid.total, 0) AS PaidAmount,
                   a.amount - COALESCE(paid.total, 0) AS RemainingAmount,
                   COALESCE(ins.cnt, 0)::int AS InstallmentsCount,
                   COALESCE(ins.paid_cnt, 0)::int AS PaidInstallments,
                   CASE WHEN COALESCE(paid.total, 0) <= 0 THEN 'open'
                        WHEN COALESCE(paid.total, 0) < a.amount THEN 'partial'
                        ELSE 'settled' END AS SettleStatus,
                   a.status AS Status, a.notes AS Notes, a.journal_entry_id AS JournalEntryId,
                   a.created_at AS CreatedAt, a.created_by AS CreatedBy
            FROM employee_advances a
            JOIN branches b ON b.id = a.branch_id
            JOIN employees e ON e.id = a.employee_id
            JOIN accounts acc ON acc.id = a.charge_account_id
            LEFT JOIN (SELECT advance_id, SUM(amount) AS total
                       FROM employee_advance_settlements
                       WHERE advance_id IS NOT NULL GROUP BY advance_id) paid ON paid.advance_id = a.id
            LEFT JOIN (SELECT advance_id, COUNT(*) AS cnt,
                              COUNT(*) FILTER (WHERE status = 'paid') AS paid_cnt
                       FROM employee_advance_installments GROUP BY advance_id) ins
                   ON ins.advance_id = a.id
            WHERE (@branchId::uuid IS NULL OR a.branch_id = @branchId)
              AND (@employeeId::uuid IS NULL OR a.employee_id = @employeeId)
              AND (@from::date IS NULL OR a.doc_date >= @from)
              AND (@to::date IS NULL OR a.doc_date <= @to)
              AND (@status = 'all'
                   OR (@status = 'open' AND COALESCE(paid.total, 0) <= 0)
                   OR (@status = 'partial' AND COALESCE(paid.total, 0) > 0
                       AND COALESCE(paid.total, 0) < a.amount)
                   OR (@status = 'settled' AND COALESCE(paid.total, 0) >= a.amount))
            ORDER BY a.doc_date DESC, a.doc_no DESC
            LIMIT @limit
            """, new
        {
            branchId = filter.BranchId, employeeId = filter.EmployeeId, from = filter.From,
            to = filter.To, status = NormalizeStatus(filter.Status),
            limit = Math.Clamp(filter.Limit, 1, 2000)
        }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<EmployeeAdvanceMovement>> ListMovementsAsync(Guid advanceId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<EmployeeAdvanceMovement>(new CommandDefinition("""
            SELECT s.id AS Id, s.doc_no AS DocNo, s.settle_date AS SettleDate, s.amount AS Amount,
                   s.method AS Method, t.name_ar AS TreasuryName, o.name_ar AS OffsetAccountName,
                   c.name_ar AS CreditAccountName, e.name_ar AS EmployeeName,
                   s.advance_id AS AdvanceId, s.source_line_id AS SourceLineId,
                   s.journal_entry_id AS JournalEntryId, s.notes AS Notes, s.created_at AS CreatedAt
            FROM employee_advance_settlements s
            LEFT JOIN treasuries t ON t.id = s.treasury_id
            JOIN accounts o ON o.id = s.offset_account_id
            JOIN accounts c ON c.id = s.credit_account_id
            LEFT JOIN employees e ON e.id = s.employee_id
            WHERE s.advance_id = @advanceId
            ORDER BY s.settle_date, s.created_at
            """, new { advanceId }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<EmployeeAdvanceInstallment>> ListInstallmentsAsync(Guid advanceId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<EmployeeAdvanceInstallment>(new CommandDefinition("""
            SELECT id AS Id, advance_id AS AdvanceId, no AS No, due_date AS DueDate,
                   amount AS Amount, paid_amount AS PaidAmount, status AS Status
            FROM employee_advance_installments
            WHERE advance_id = @advanceId
            ORDER BY no
            """, new { advanceId }, cancellationToken: ct))).ToList();
    }

    /// <summary>
    /// التسجيلات الجديدة (المُرحَّلة) على **كل الحسابات المربوطة**: الحسابات المضافة يدويًا في الشاشة
    /// (أي عدد، مع موظف لكل حساب — 0227)، ثم حساب سلف الموظفين العام من إعدادات الترحيل، ثم حساب
    /// تحميل الجلسة العلاجية من ملف كل موظف. الاسم يُؤخذ: الربط اليدوي ← ملف الموظف ← مستند المصدر
    /// (سلفة/تنفيذ/تسوية). الحساب المشترك بين أكثر من موظف يظهر بلا اسم ويُحدَّد عند التسوية — 0226/0227.
    /// </summary>
    public async Task<IReadOnlyList<EmployeeAdvancePosting>> ListLinkedPostingsAsync(
        EmployeeAdvanceFilter filter, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<EmployeeAdvancePosting>(new CommandDefinition("""
            WITH manual AS (
                SELECT account_id,
                       COUNT(DISTINCT employee_id) AS owners,
                       (array_agg(employee_id) FILTER (WHERE employee_id IS NOT NULL))[1] AS employee_id,
                       MIN(kind) AS kind
                FROM employee_advance_linked_accounts
                GROUP BY account_id
            ), prof AS (
                SELECT e.treatment_account_id AS account_id, COUNT(*)::int AS owners,
                       (array_agg(e.id))[1] AS employee_id
                FROM employees e
                WHERE e.treatment_account_id IS NOT NULL AND e.is_active
                GROUP BY e.treatment_account_id
            ), meter AS (
                -- حساب جهة التحميل المسجَّل في مستند تسوية العدّاد (يُخزَّن دائمًا وقت التسجيل):
                -- يظهر السطر في «التسجيلات المربوطة» حتى لو لم يكن حساب علاج حاليًا — 0230.
                SELECT am.account_id, COUNT(DISTINCT am.employee_id)::int AS owners,
                       (array_agg(am.employee_id))[1] AS employee_id
                FROM asset_meter_adjustments am
                WHERE am.employee_id IS NOT NULL AND am.account_id IS NOT NULL
                GROUP BY am.account_id
            ), mapping AS (
                -- سطر واحد لكل حساب (قد يتكرر الحساب في أكثر من مصدر) حتى لا تتكرر الحركات — 0230.
                SELECT u.account_id, MAX(u.owners) AS owners, MIN(u.kind) AS kind,
                       (array_agg(u.employee_id) FILTER (WHERE u.employee_id IS NOT NULL))[1]
                           AS employee_id
                FROM (
                    SELECT m.account_id, m.owners, m.employee_id, m.kind
                    FROM manual m
                    UNION ALL
                    SELECT pd.account_id, 0, NULL::uuid, 'advance'
                    FROM posting_defaults pd
                    WHERE pd.setting_key = 'employee_advances' AND pd.account_id IS NOT NULL
                    UNION ALL
                    -- حساب **جزاءات الموظفين** المربوط في إعدادات الحسابات — 0234.
                    SELECT pd.account_id, 0, NULL::uuid, 'penalty'
                    FROM posting_defaults pd
                    WHERE pd.setting_key = 'employee_penalties' AND pd.account_id IS NOT NULL
                    UNION ALL
                    -- حسابات **عجز الخزينة** التي يُرحَّل عليها العجز عند اعتماد الشفت (للخزائن
                    -- التي أُلغي فيها خيار حساب سلف العاملين) — تُعرض لتُسوَّى لاحقًا — 0235.
                    -- خزائن وضع account مستثناة (سطورها على الحساب الآخر لا تدخل التبويب أبداً)؛
                    -- وخزائن وضع penalty تبقى (سطورها التاريخية على حساب العجز القديم ما زالت
                    -- تُسوَّى يدوياً) — إصلاح التحقق، سيناريو 25.
                    SELECT COALESCE(t.over_short_account_id, pd2.account_id), 0, NULL::uuid,
                           'shortage'
                    FROM treasuries t
                    LEFT JOIN posting_defaults pd2
                           ON pd2.setting_key = 'cash_over_short'
                    WHERE NOT t.over_short_use_advances_account
                      AND t.shortage_charge_mode <> 'account'
                      AND COALESCE(t.over_short_account_id, pd2.account_id) IS NOT NULL
                    GROUP BY COALESCE(t.over_short_account_id, pd2.account_id)
                    UNION ALL
                    SELECT p.account_id, p.owners, p.employee_id, 'treatment'
                    FROM prof p
                    UNION ALL
                    SELECT mt.account_id, mt.owners, mt.employee_id, 'treatment'
                    FROM meter mt
                ) u
                GROUP BY u.account_id
            )
            SELECT l.id AS LineId, je.id AS EntryId, je.reference AS EntryNo,
                   je.entry_date AS EntryDate, je.branch_id AS BranchId, b.name_ar AS BranchName,
                   l.account_id AS AccountId, acc.name_ar AS AccountName, l.description AS Description,
                   je.reference AS Reference, l.debit AS Debit, l.credit AS Credit,
                   COALESCE(emp.id, src.employee_id, l_emp.id) AS EmployeeId,
                   COALESCE(emp.name_ar, src.employee_name, l_emp.name_ar) AS EmployeeName,
                   CASE WHEN COALESCE(emp.id, src.employee_id, l_emp.id) IS NOT NULL
                             AND mp.kind = 'penalty' THEN 'penalty'
                        WHEN COALESCE(emp.id, src.employee_id, l_emp.id) IS NOT NULL
                             AND mp.kind = 'treatment' THEN 'treatment_account'
                        WHEN mp.kind = 'shortage' THEN 'shortage'
                        WHEN COALESCE(emp.id, src.employee_id, l_emp.id) IS NOT NULL
                             THEN 'treatment_account'
                        WHEN mp.owners > 1 THEN 'treatment_account_shared'
                        ELSE 'advances_account' END AS Kind,
                   je.source_type AS SourceType, COALESCE(st.total, 0) AS SettledAmount,
                   EXISTS (SELECT 1 FROM employee_advance_settlements s2
                           LEFT JOIN journal_entries je2 ON je2.id = s2.journal_entry_id
                           WHERE s2.source_line_id = l.id AND s2.method = 'payroll'
                             AND (s2.journal_entry_id IS NULL OR je2.status = 'draft'))
                       AS PendingPayroll
            FROM journal_entry_lines l
            JOIN journal_entries je ON je.id = l.entry_id
            JOIN branches b ON b.id = je.branch_id
            JOIN accounts acc ON acc.id = l.account_id
            JOIN mapping mp ON mp.account_id = l.account_id
            LEFT JOIN employees emp ON mp.owners = 1 AND emp.id = mp.employee_id
            -- الموظف المُسند على سطر القيد نفسه (جزاءات الموظفين) — 0234.
            LEFT JOIN employees l_emp ON l_emp.id = l.employee_id
            LEFT JOIN LATERAL (
                -- اسم الموظف من مستند المصدر (اختيار الموظف وقت الصرف)
                SELECT e2.id AS employee_id, e2.name_ar AS employee_name
                FROM (
                    SELECT ea.employee_id
                    FROM employee_advances ea
                    WHERE je.source_type = 'employee_advance' AND ea.id = je.source_id
                    UNION ALL
                    SELECT COALESCE(bk.assigned_employee_id, bl.employee_id)
                    FROM booking_execution_lines el
                    JOIN booking_lines bl ON bl.id = el.booking_line_id
                    JOIN bookings bk ON bk.id = bl.booking_id
                    WHERE je.source_type = 'execution' AND el.id = je.source_id
                    UNION ALL
                    SELECT s2.employee_id
                    FROM employee_advance_settlements s2
                    WHERE je.source_type = 'employee_advance_settlement' AND s2.id = je.source_id
                    UNION ALL
                    -- تسويات عدّاد الأجهزة: الموظف المحمَّل عليه الفرق معروف في مستند التسوية
                    -- نفسه، فيظهر باسمه حتى لو كان حساب العلاج مشتركًا بين أكثر من موظف — 0230.
                    SELECT am.employee_id
                    FROM asset_meter_adjustments am
                    WHERE je.source_type = 'meter_adjustment' AND am.id = je.source_id
                      AND am.employee_id IS NOT NULL
                    UNION ALL
                    -- صف جزاء مسجَّل على السطر نفسه (عجز شفت مُسند لموظف مثلاً): الموظف
                    -- المسؤول معروف في صف الجزاء، فيظهر السطر باسمه وبنوع «جزاء» — 0240.
                    SELECT p.employee_id
                    FROM employee_penalties p
                    WHERE p.source_line_id = l.id
                ) src0
                JOIN employees e2 ON e2.id = src0.employee_id
                LIMIT 1
            ) src ON true
            LEFT JOIN (SELECT source_line_id, SUM(amount) AS total
                       FROM employee_advance_settlements
                       WHERE source_line_id IS NOT NULL GROUP BY source_line_id) st
                   ON st.source_line_id = l.id
            WHERE je.status = 'posted'
              AND COALESCE(je.source_type, '') NOT IN ('employee_advance',
                                                       'employee_advance_settlement')
              -- تُعرض التسجيلات **حتى بعد تسويتها** (المسوَّى يظهر بمتبقٍ صفر) — 0235.
              AND (@branchId::uuid IS NULL OR je.branch_id = @branchId)
              AND (@employeeId::uuid IS NULL
                   OR COALESCE(emp.id, src.employee_id, l_emp.id) = @employeeId)
              AND (@from::date IS NULL OR je.entry_date >= @from)
              AND (@to::date IS NULL OR je.entry_date <= @to)
            ORDER BY je.entry_date DESC, je.id DESC, l.line_no
            LIMIT @limit
            """, new
        {
            branchId = filter.BranchId, employeeId = filter.EmployeeId, from = filter.From,
            to = filter.To, limit = Math.Clamp(filter.Limit, 1, 2000)
        }, cancellationToken: ct))).ToList();
    }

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
                decimal Debit, decimal Credit, decimal Settled)>(new CommandDefinition("""
                SELECT l.account_id AS AccountId, je.branch_id AS BranchId, l.debit AS Debit,
                       l.credit AS Credit,
                       COALESCE((SELECT SUM(s.amount) FROM employee_advance_settlements s
                                 WHERE s.source_line_id = l.id), 0) AS Settled
                FROM journal_entry_lines l
                JOIN journal_entries je ON je.id = l.entry_id
                WHERE l.id = @lineId
                """, new { lineId = input.SourceLineId }, tx, cancellationToken: ct));
            if (line.AccountId == Guid.Empty)
                throw new ValidationAppException("validation.line_not_found");
            branchId = line.BranchId;
            creditAccount = line.AccountId;
            available = Math.Max(line.Debit - line.Credit, 0) - line.Settled;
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
        if ((input.AdvanceInstallments.Count == 0 || loanBudget <= 0)
            && (input.Penalties.Count == 0 || penaltyBudget <= 0))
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
        CancellationToken ct)
    {
        var existing = installmentId is { } instId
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
                 journal_entry_id, notes, created_by, origin)
            VALUES (@id, @docNo, @branchId, @employeeId, @advanceId, @sourceLineId,
                    @installmentId, @date, @amount, 'payroll', NULL, @offset, @credit,
                    @runId, @payrollItemId, NULL, @notes, @userId, 'engine')
            """, new
        {
            id = Guid.CreateVersion7(), docNo, branchId, employeeId = input.EmployeeId,
            advanceId, sourceLineId, installmentId, date = input.SettleDate, amount,
            offset = offsetAccountId, credit = creditAccountId, runId = input.PayrollRunId,
            payrollItemId, notes = "خصم تلقائي من دورة المرتب", userId
        }, tx, cancellationToken: ct));
        await ApplyInstallmentPaymentAsync(connection, tx, installmentId, amount, ct);
        return 1;
    }

    /// <summary>
    /// تعديل paid_amount لقسط (سلفة أو جزاء) بالمبلغ — يفرّق بين الجدولين بمعرّف القسط.
    /// بلا قسط (جزاء بلا خطة) لا شيء يُحدَّث.
    /// </summary>
    private static async Task ApplyInstallmentPaymentAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction tx, Guid? installmentId, decimal delta, CancellationToken ct)
    {
        if (installmentId is null || delta == 0) return;
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advance_installments
            SET paid_amount = paid_amount + @delta,
                status = CASE WHEN paid_amount + @delta >= amount - 0.005 THEN 'paid'
                              ELSE 'partial' END
            WHERE id = @installmentId
            """, new { installmentId, delta }, tx, cancellationToken: ct));
        if (updated == 1) return;
        updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_penalty_installments
            SET paid_amount = paid_amount + @delta,
                status = CASE WHEN paid_amount + @delta >= amount - 0.005 THEN 'paid'
                              ELSE 'partial' END
            WHERE id = @installmentId
            """, new { installmentId, delta }, tx, cancellationToken: ct));
        if (updated == 0)
            throw new ValidationAppException("validation.installment_not_found");
    }

    public async Task<IReadOnlyList<EmployeeAdvanceLinkedAccount>> ListLinkedAccountsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<EmployeeAdvanceLinkedAccount>(new CommandDefinition("""
            WITH manual AS (
                SELECT la.id, la.account_id, la.employee_id, la.kind, la.notes, la.created_at,
                       acc.code AS account_code, acc.name_ar AS account_name,
                       e.name_ar AS employee_name
                FROM employee_advance_linked_accounts la
                JOIN accounts acc ON acc.id = la.account_id
                LEFT JOIN employees e ON e.id = la.employee_id
            ), automatic AS (
                -- حسابات السلف/الجزاءات من إعدادات الحسابات وحسابات العلاج من ملف الموظفين — 0234.
                SELECT pd.account_id,
                       CASE WHEN pd.setting_key = 'employee_penalties' THEN 'penalty'
                            ELSE 'advance' END AS kind
                FROM posting_defaults pd
                WHERE pd.account_id IS NOT NULL
                  AND pd.setting_key IN ('employee_advances', 'employee_penalties')
                UNION ALL
                SELECT e2.treatment_account_id, 'treatment'
                FROM employees e2
                WHERE e2.treatment_account_id IS NOT NULL AND e2.is_active
                GROUP BY e2.treatment_account_id
            )
            SELECT row_id AS Id, account_id AS AccountId, account_code AS AccountCode,
                   account_name AS AccountName, employee_id AS EmployeeId,
                   employee_name AS EmployeeName, kind AS Kind, notes AS Notes,
                   created_at AS CreatedAt, is_automatic AS IsAutomatic, open_postings AS OpenPostings
            FROM (
                SELECT m.id AS row_id, m.account_id, m.account_code, m.account_name,
                       m.employee_id, m.employee_name, m.kind, m.notes, m.created_at,
                       false AS is_automatic,
                       (SELECT COUNT(*)::int FROM journal_entry_lines l
                        JOIN journal_entries je ON je.id = l.entry_id
                        WHERE l.account_id = m.account_id AND je.status = 'posted'
                          AND COALESCE(je.source_type, '') <> 'employee_advance'
                          AND l.debit > l.credit) AS open_postings
                FROM manual m
                UNION ALL
                SELECT a.account_id, a.account_id, acc.code, acc.name_ar, NULL::uuid,
                       NULL::text, a.kind, NULL::text, now(), true,
                       (SELECT COUNT(*)::int FROM journal_entry_lines l
                        JOIN journal_entries je ON je.id = l.entry_id
                        WHERE l.account_id = a.account_id AND je.status = 'posted'
                          AND COALESCE(je.source_type, '') <> 'employee_advance'
                          AND l.debit > l.credit)
                FROM automatic a
                JOIN accounts acc ON acc.id = a.account_id
                WHERE NOT EXISTS (SELECT 1 FROM employee_advance_linked_accounts la2
                                  WHERE la2.account_id = a.account_id)
            ) rows
            ORDER BY account_code, employee_name
            """, cancellationToken: ct))).ToList();
    }

    public async Task<EmployeeAdvanceLinkedAccount> AddLinkedAccountAsync(
        EmployeeAdvanceLinkedAccountInput input, Guid userId, CancellationToken ct = default)
    {
        if (input.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.Kind is not ("advance" or "treatment"))
            throw new ValidationAppException("validation.required_fields");
        var employeeId = input.EmployeeId is { } employee && employee != Guid.Empty ? employee : (Guid?)null;

        await using var connection = await _factory.OpenAsync(ct);
        var exists = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM employee_advance_linked_accounts
            WHERE account_id = @accountId AND employee_id IS NOT DISTINCT FROM @employeeId
            """, new { accountId = input.AccountId, employeeId }, cancellationToken: ct));
        if (exists is not null)
            throw new ValidationAppException("validation.linked_account_exists");

        var id = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_advance_linked_accounts (id, account_id, employee_id, kind, notes,
                                                          created_by)
            VALUES (@id, @accountId, @employeeId, @kind, @notes, @userId)
            """, new { id, accountId = input.AccountId, employeeId, kind = input.Kind,
            notes = input.Notes, userId }, cancellationToken: ct));

        return (await connection.QuerySingleAsync<EmployeeAdvanceLinkedAccount>(new CommandDefinition("""
            SELECT la.id AS Id, la.account_id AS AccountId, acc.code AS AccountCode,
                   acc.name_ar AS AccountName, la.employee_id AS EmployeeId,
                   e.name_ar AS EmployeeName, la.kind AS Kind, la.notes AS Notes,
                   la.created_at AS CreatedAt, 0 AS OpenPostings
            FROM employee_advance_linked_accounts la
            JOIN accounts acc ON acc.id = la.account_id
            LEFT JOIN employees e ON e.id = la.employee_id
            WHERE la.id = @id
            """, new { id }, cancellationToken: ct)));
    }

    public async Task RemoveLinkedAccountAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var removed = await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM employee_advance_linked_accounts WHERE id = @id", new { id },
            cancellationToken: ct));
        if (removed == 0)
            throw new ValidationAppException("validation.linked_account_not_found");
    }

    private static string NormalizeStatus(string? status) =>
        status is EmployeeAdvanceSettleStatuses.Open or EmployeeAdvanceSettleStatuses.Partial
            or EmployeeAdvanceSettleStatuses.Settled
            ? status
            : EmployeeAdvanceSettleStatuses.All;
}

/// <summary>طلب إنشاء خطة تقسيط لجزاء — يطابق EmployeeAdvancePlanInput حرفياً + SourceLineId — 0240.</summary>
public sealed class PenaltyPlanInput
{
    public Guid PenaltyId { get; set; }
    /// <summary>سطر قيد الجزاء — يُحلّ منه PenaltyId إن كان فارغاً.</summary>
    public Guid? SourceLineId { get; set; }
    public int Count { get; set; } = 1;
    public DateTime FirstDueDate { get; set; } = DateTime.Today;
    /// <summary>كل كم شهر قسط (1 = شهري).</summary>
    public int EveryMonths { get; set; } = 1;
    /// <summary>إجمالي المقسَّم (افتراضياً المتبقي من الجزاء).</summary>
    public decimal? TotalAmount { get; set; }
}

/// <summary>مدخلات استهلاك المحرك لدورة واحدة: الأقساط/الجزاءات المستحقة + المخصوم فعلاً — الإصلاح 1.</summary>
public sealed record PayrollEngineConsumptionInput(
    Guid PayrollRunId,
    Guid EmployeeId,
    DateOnly SettleDate,
    Guid? LoanItemId,
    Guid? LoanItemAccountId,
    Guid? PenaltyItemId,
    Guid? PenaltyItemAccountId,
    IReadOnlyList<DueAdvanceInstallmentRow> AdvanceInstallments,
    IReadOnlyList<DuePenaltyRow> Penalties,
    decimal LoanDeducted,
    decimal PenaltyDeducted);
