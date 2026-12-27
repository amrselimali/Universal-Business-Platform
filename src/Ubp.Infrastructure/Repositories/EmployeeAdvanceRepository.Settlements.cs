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
              AND (@canViewSenior OR NOT e.is_senior_management)
            ORDER BY a.doc_date DESC, a.doc_no DESC
            LIMIT @limit
            """, new
        {
            branchId = filter.BranchId, employeeId = filter.EmployeeId, from = filter.From,
            to = filter.To, status = NormalizeStatus(filter.Status),
            limit = Math.Clamp(filter.Limit, 1, 2000), canViewSenior = CanViewSenior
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
                   s.journal_entry_id AS JournalEntryId, s.notes AS Notes, s.created_at AS CreatedAt,
                   s.payroll_run_id AS PayrollRunId, pr.status AS PayrollRunStatus,
                   s.installment_id AS InstallmentId
            FROM employee_advance_settlements s
            LEFT JOIN payroll_runs pr ON pr.id = s.payroll_run_id
            LEFT JOIN treasuries t ON t.id = s.treasury_id
            JOIN accounts o ON o.id = s.offset_account_id
            JOIN accounts c ON c.id = s.credit_account_id
            LEFT JOIN employees e ON e.id = s.employee_id
            WHERE s.advance_id = @advanceId
              AND (@canViewSenior OR e.id IS NULL OR NOT e.is_senior_management)
            ORDER BY s.settle_date, s.created_at
            """, new { advanceId, canViewSenior = CanViewSenior },
            cancellationToken: ct))).ToList();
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
              AND (@canViewSenior OR NOT EXISTS (SELECT 1 FROM employee_advances a
                    JOIN employees se ON se.id = a.employee_id
                    WHERE a.id = @advanceId AND se.is_senior_management))
            ORDER BY no
            """, new { advanceId, canViewSenior = CanViewSenior },
            cancellationToken: ct))).ToList();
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
                   CASE WHEN bc.id IS NOT NULL THEN 'penalty'
                        WHEN COALESCE(emp.id, src.employee_id, l_emp.id) IS NOT NULL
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
                       AS PendingPayroll,
                   (SELECT s3.id FROM employee_advance_settlements s3
                    LEFT JOIN payroll_runs pr3 ON pr3.id = s3.payroll_run_id
                    WHERE s3.source_line_id = l.id AND s3.method = 'payroll'
                      AND s3.payroll_run_id IS NOT NULL
                      AND s3.journal_entry_id IS NULL
                      AND COALESCE(pr3.status, '') NOT IN
                          ('posted', 'partially_paid', 'paid', 'closed')
                    ORDER BY s3.created_at, s3.id LIMIT 1)
                       AS PendingPayrollSettlementId
            FROM journal_entry_lines l
            JOIN journal_entries je ON je.id = l.entry_id
            JOIN branches b ON b.id = je.branch_id
            JOIN accounts acc ON acc.id = l.account_id
            LEFT JOIN mapping mp ON mp.account_id = l.account_id
            -- سطر تحميل جلسة محجوزة على موظف (0283): يظهر بنوع «جزاء» لتتم تسويته/
            -- تقسيطه من شاشة السلف ولو لم يكن حسابه مربوطًا — جلسات POS لا تظهر بهذا.
            LEFT JOIN LATERAL (
                SELECT p.id FROM employee_penalties p
                WHERE p.source_line_id = l.id AND p.source_type = 'booking_charge'
                LIMIT 1
            ) bc ON true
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
              AND (mp.account_id IS NOT NULL OR bc.id IS NOT NULL)
              AND COALESCE(je.source_type, '') NOT IN ('employee_advance',
                                                       'employee_advance_settlement')
              -- تُعرض التسجيلات **حتى بعد تسويتها** (المسوَّى يظهر بمتبقٍ صفر) — 0235.
              AND (@branchId::uuid IS NULL OR je.branch_id = @branchId)
              AND (@employeeId::uuid IS NULL
                   OR COALESCE(emp.id, src.employee_id, l_emp.id) = @employeeId)
              AND (@from::date IS NULL OR je.entry_date >= @from)
              AND (@to::date IS NULL OR je.entry_date <= @to)
              AND (@canViewSenior OR NOT EXISTS (SELECT 1 FROM employees se
                    WHERE se.id = COALESCE(emp.id, src.employee_id, l_emp.id)
                      AND se.is_senior_management))
            ORDER BY je.entry_date DESC, je.id DESC, l.line_no
            LIMIT @limit
            """, new
        {
            branchId = filter.BranchId, employeeId = filter.EmployeeId, from = filter.From,
            to = filter.To, limit = Math.Clamp(filter.Limit, 1, 2000),
            canViewSenior = CanViewSenior
        }, cancellationToken: ct))).ToList();
    }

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
    decimal PenaltyDeducted,
    Guid? SessionItemId = null,
    Guid? SessionItemAccountId = null,
    IReadOnlyList<DueEmployeeSessionRow>? EmployeeSessions = null,
    decimal SessionDeducted = 0m);
