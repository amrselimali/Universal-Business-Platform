using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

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
                   a.created_at AS CreatedAt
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
                    SELECT COALESCE(t.over_short_account_id, pd2.account_id), 0, NULL::uuid,
                           'shortage'
                    FROM treasuries t
                    LEFT JOIN posting_defaults pd2
                           ON pd2.setting_key = 'cash_over_short'
                    WHERE NOT t.over_short_use_advances_account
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
                Guid ChargeAccountId, decimal Amount, decimal Paid)>(new CommandDefinition("""
                SELECT a.employee_id AS EmployeeId, a.branch_id AS BranchId,
                       a.charge_account_id AS ChargeAccountId, a.amount AS Amount,
                       COALESCE((SELECT SUM(s.amount) FROM employee_advance_settlements s
                                 WHERE s.advance_id = a.id), 0) AS Paid
                FROM employee_advances a
                WHERE a.id = @advanceId
                """, new { advanceId }, tx, cancellationToken: ct));
            if (advance.EmployeeId == Guid.Empty)
                throw new ValidationAppException("validation.advance_not_found");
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
            var item = await connection.QuerySingleOrDefaultAsync<(Guid? AccountId, Guid Id)>(
                new CommandDefinition("""
                    SELECT account_id AS AccountId, id AS Id
                    FROM payroll_items WHERE id = @id AND is_active
                    """, new { id = requestedItem }, tx, cancellationToken: ct));
            if (item.Id == Guid.Empty)
                throw new ValidationAppException("validation.payroll_item_required");
            if (item.AccountId is null || item.AccountId == Guid.Empty)
                throw new ValidationAppException("validation.payroll_item_account_missing");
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

    /// <summary>
    /// ترحيل المرتب: إنشاء وترحيل قيود تسويات «ضمن المرتب» لهذه الدورة — **لا قيد قبل الترحيل**.
    /// القيد يتبع طبيعة **بند المرتب**: خصم ⇒ مدين حساب البند / دائن حساب الموظف،
    /// إضافة ⇒ مدين حساب الموظف / دائن حساب البند — 0236.
    /// </summary>
    public async Task<int> PostPendingPayrollSettlementsAsync(Guid payrollRunId, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var rows = (await connection.QueryAsync<(Guid SettlementId, Guid BranchId,
            decimal Amount, DateTime SettleDate, string? DocNo, Guid CreditAccountId,
            Guid ItemAccountId, string Nature)>(new CommandDefinition("""
                SELECT s.id AS SettlementId, s.branch_id AS BranchId, s.amount AS Amount,
                       s.settle_date AS SettleDate, s.doc_no AS DocNo,
                       s.credit_account_id AS CreditAccountId,
                       pi.account_id AS ItemAccountId, pi.nature AS Nature
                FROM employee_advance_settlements s
                JOIN payroll_items pi ON pi.id = s.payroll_item_id
                WHERE s.payroll_run_id = @payrollRunId AND s.journal_entry_id IS NULL
                  AND pi.account_id IS NOT NULL
                ORDER BY s.created_at
                FOR UPDATE OF s
                """, new { payrollRunId }, tx, cancellationToken: ct))).ToList();

        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'general' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var count = 0;
        foreach (var row in rows)
        {
            var entryId = Guid.CreateVersion7();
            var description = $"تسوية سلفة موظف ضمن المرتب {row.DocNo}";
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entries
                    (id, journal_id, branch_id, entry_date, reference, description, status,
                     source_type, source_id, total_debit, total_credit, created_by)
                VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                        'employee_advance_settlement', @sourceId, @amount, @amount, @userId)
                """, new { entryId, journalId, branchId = row.BranchId, date = row.SettleDate,
                    docNo = row.DocNo, description, sourceId = row.SettlementId,
                    amount = row.Amount, userId }, tx, cancellationToken: ct));

            var deduction = string.Equals(row.Nature, PayrollItemNatures.Deduction,
                StringComparison.OrdinalIgnoreCase);
            var debit = deduction ? row.ItemAccountId : row.CreditAccountId;
            var credit = deduction ? row.CreditAccountId : row.ItemAccountId;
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
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE employee_advance_settlements SET journal_entry_id = @entryId
                WHERE id = @settlementId
                """, new { entryId, settlementId = row.SettlementId }, tx,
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

        await tx.CommitAsync(ct);
        return count;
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
            case EmployeeAdvanceSettlementMethods.Payroll:
            {
                if (input.OffsetAccountId is { } payrollOffset && payrollOffset != Guid.Empty)
                    return (await RequirePartyFreeAccountAsync(connection, tx, payrollOffset, ct), null);
                var payrollAccount = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                    SELECT account_id FROM posting_defaults
                    WHERE account_id IS NOT NULL
                      AND setting_key IN ('payroll_deductions_payable', 'payroll_payable')
                    ORDER BY CASE setting_key WHEN 'payroll_deductions_payable' THEN 0 ELSE 1 END
                    LIMIT 1
                    """, transaction: tx, cancellationToken: ct));
                if (payrollAccount is null || payrollAccount == Guid.Empty)
                    throw new ValidationAppException("validation.posting_account_missing",
                        new Dictionary<string, string>
                        {
                            ["key"] = PostingKeys.PayrollDeductionsPayable, ["module"] = "payroll"
                        });
                return (await RequirePartyFreeAccountAsync(connection, tx, payrollAccount.Value, ct), null);
            }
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

        var advance = await connection.QuerySingleOrDefaultAsync<(Guid EmployeeId, decimal Amount,
            decimal Paid)>(new CommandDefinition("""
            SELECT a.employee_id AS EmployeeId, a.amount AS Amount,
                   COALESCE((SELECT SUM(s.amount) FROM employee_advance_settlements s
                             WHERE s.advance_id = a.id), 0) AS Paid
            FROM employee_advances a
            WHERE a.id = @advanceId
            """, new { advanceId = input.AdvanceId }, tx, cancellationToken: ct));
        if (advance.EmployeeId == Guid.Empty)
            throw new ValidationAppException("validation.advance_not_found");

        var remaining = advance.Amount - advance.Paid;
        if (remaining <= 0)
            throw new ValidationAppException("validation.advance_already_settled");

        // لا يُعاد بناء خطة بدأ سدادها (حفاظًا على تاريخ التحصيل).
        var started = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*)::int FROM employee_advance_installments
            WHERE advance_id = @advanceId AND paid_amount > 0
            """, new { advanceId = input.AdvanceId }, tx, cancellationToken: ct));
        if (started > 0)
            throw new ValidationAppException("validation.advance_plan_locked");

        var total = input.TotalAmount is { } requested && requested > 0
            ? decimal.Round(requested, 4)
            : remaining;
        if (total > remaining + 0.005m)
            throw new ValidationAppException("validation.advance_over_settle");

        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM employee_advance_installments WHERE advance_id = @advanceId",
            new { advanceId = input.AdvanceId }, tx, cancellationToken: ct));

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

        await tx.CommitAsync(ct);
        return plan;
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
