using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>استعلامات أدلة تحققات 0304 (الجزء الرابع: 12–14) — قراءة فقط.</summary>
public sealed partial class PayrollValidationRepository
{
    /// <summary>
    /// 12) موظف بالساعة (بند مفعّل له يُحسب من ساعات العمل أو سعر
    /// الساعة) بلا سعر ساعة صريح في ملفه أو بلا ساعات عمل في الفترة.
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> HourlyMissingRateOrHoursAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            WITH hourly AS (
                SELECT DISTINCT ei.employee_id, pi.name_ar, pi.name_en
                FROM payroll_employee_items ei
                JOIN payroll_items pi ON pi.id = ei.payroll_item_id
                JOIN payroll_item_versions v ON v.payroll_item_id = pi.id
                     AND v.effective_from <= @salaryTo
                     AND (v.effective_to IS NULL OR v.effective_to >= @salaryFrom)
                JOIN payroll_formulas f ON f.code = v.formula_code AND f.is_active
                WHERE ei.is_active
                  AND f.expression ~ '\m(WORKED_HOURS|HOURLY_RATE)\M')
            SELECT {EmpCols}, 1 AS Count,
                   COALESCE(att.hours, 0) AS Amount,
                   COALESCE(p.hourly_rate, 0) AS Amount2,
                   CASE WHEN COALESCE(p.hourly_rate, 0) <= 0
                             AND COALESCE(att.hours, 0) <= 0 THEN 'both'
                        WHEN COALESCE(p.hourly_rate, 0) <= 0 THEN 'no_rate'
                        ELSE 'no_hours' END AS Reason,
                   string_agg(DISTINCT h.name_ar, '، ') AS Sample,
                   string_agg(DISTINCT COALESCE(h.name_en, h.name_ar), ', ')
                       AS SampleEn
            FROM hourly h
            JOIN employees e ON e.id = h.employee_id
            LEFT JOIN payroll_employee_profiles p ON p.employee_id = e.id
            LEFT JOIN LATERAL (
                SELECT COALESCE(SUM(worked_hours), 0) AS hours
                FROM attendance_daily
                WHERE employee_id = e.id AND work_date BETWEEN @from AND @to) att
                ON true
            WHERE (COALESCE(p.hourly_rate, 0) <= 0 OR COALESCE(att.hours, 0) <= 0)
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId OR e.branch_id IS NULL)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en, att.hours, p.hourly_rate
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            branchId = run.BranchId, from = run.VariablesFrom, to = run.VariablesTo,
            salaryFrom = run.SalaryFrom, salaryTo = run.SalaryTo, executorsOnly
        }, ct);

    /// <summary>
    /// 13) فرق بين مجموع بنود نتيجة الموظف وإجماليها: مجموع الاستحقاقات
    /// مقابل الإجمالي، ومجموع الخصومات مقابل الخصومات، والإجمالي ناقص
    /// الخصومات مقابل الصافي — البنود المعلوماتية وحصة الشركة خارجة.
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> ResultLinesMismatchAsync(
        PayrollRun run, decimal tolerance, bool executorsOnly,
        CancellationToken ct = default) =>
        QueryRowsAsync($"""
            SELECT {EmpCols}, 1 AS Count,
                   COALESCE(SUM(d.amount) FILTER (WHERE
                       d.item_code IN ('BASIC', 'NET_ROUNDING')
                       OR (pi.id IS NOT NULL AND pi.category_code = 'earning'
                           AND pi.affects_net_salary AND NOT pi.employer_borne)), 0)
                       AS Amount,
                   r.gross_amount AS Amount2,
                   COALESCE(SUM(d.amount) FILTER (WHERE
                       d.item_code IN ('SOCIAL_INSURANCE_EMPLOYEE',
                           'HEALTH_INSURANCE_EMPLOYEE', 'INCOME_TAX')
                       OR d.item_code LIKE '%\_EMPLOYEE\_SHARE'
                       OR (pi.id IS NOT NULL AND pi.category_code <> 'earning'
                           AND pi.affects_net_salary AND NOT pi.employer_borne)), 0)
                       AS Amount3,
                   r.deductions_amount AS Amount4,
                   r.net_amount::text AS Sample
            FROM payroll_results r
            JOIN employees e ON e.id = r.employee_id
            LEFT JOIN payroll_result_details d ON d.payroll_result_id = r.id
            LEFT JOIN payroll_items pi ON pi.code = d.item_code
            WHERE r.payroll_run_id = @runId
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en, r.id,
                     r.gross_amount, r.deductions_amount, r.net_amount
            HAVING ABS(COALESCE(SUM(d.amount) FILTER (WHERE
                       d.item_code IN ('BASIC', 'NET_ROUNDING')
                       OR (pi.id IS NOT NULL AND pi.category_code = 'earning'
                           AND pi.affects_net_salary AND NOT pi.employer_borne)), 0)
                   - r.gross_amount) > @tolerance
                OR ABS(COALESCE(SUM(d.amount) FILTER (WHERE
                       d.item_code IN ('SOCIAL_INSURANCE_EMPLOYEE',
                           'HEALTH_INSURANCE_EMPLOYEE', 'INCOME_TAX')
                       OR d.item_code LIKE '%\_EMPLOYEE\_SHARE'
                       OR (pi.id IS NOT NULL AND pi.category_code <> 'earning'
                           AND pi.affects_net_salary AND NOT pi.employer_borne)), 0)
                   - r.deductions_amount) > @tolerance
                OR ABS(r.gross_amount - r.deductions_amount - r.net_amount)
                   > @tolerance
            ORDER BY e.name_ar LIMIT 200
            """, new { runId = run.Id, tolerance, executorsOnly }, ct);

    /// <summary>
    /// 14) مسودات غير معتمدة تؤثر على حساب المرتبات، كل نوع بعدده
    /// ومبلغه: شفتات مفتوحة، شفتات مقفلة غير معتمدة المراجعة، قيود
    /// مسودة، سلف مسودة، تسويات مرتبات مسودة، جلسات موظفين مسودة،
    /// تحميلات مسودة، تنفيذات جلسات مسودة، إجازات معلقة (مبلغها أيام).
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> UnapprovedDraftsAsync(
        PayrollRun run, CancellationToken ct = default) =>
        QueryRowsAsync("""
            SELECT 'open_shifts' AS Reason, COUNT(*)::int AS Count,
                   COALESCE(SUM(expected_cash), 0) AS Amount
            FROM cashier_shifts
            WHERE status IN ('open', 'reopened')
              AND opened_at::date <= @to
              AND (@branchId::uuid IS NULL OR branch_id = @branchId)
            UNION ALL
            SELECT 'unreviewed_shifts', COUNT(*)::int,
                   COALESCE(SUM(expected_cash), 0)
            FROM cashier_shifts
            WHERE status = 'closed' AND review_status <> 'reviewed'
              AND closed_at::date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR branch_id = @branchId)
            UNION ALL
            SELECT 'draft_journals', COUNT(*)::int,
                   COALESCE(SUM(total_debit), 0)
            FROM journal_entries
            WHERE status = 'draft' AND entry_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR branch_id = @branchId)
            UNION ALL
            SELECT 'draft_advances', COUNT(*)::int, COALESCE(SUM(amount), 0)
            FROM employee_advances
            WHERE status = 'draft' AND doc_date <= @to
              AND (@branchId::uuid IS NULL OR branch_id = @branchId)
            UNION ALL
            SELECT 'draft_adjustments', COUNT(*)::int,
                   COALESCE(SUM(ABS(a.amount)), 0)
            FROM payroll_adjustments a
            JOIN employees e ON e.id = a.employee_id
            WHERE lower(a.status) = 'draft'
              AND a.effective_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId OR e.branch_id IS NULL)
            UNION ALL
            SELECT 'draft_employee_sessions', COUNT(*)::int,
                   COALESCE(SUM(total_amount), 0)
            FROM employee_sessions
            WHERE status = 'draft' AND session_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR branch_id = @branchId)
            UNION ALL
            SELECT 'draft_charges', COUNT(*)::int, COALESCE(SUM(amount), 0)
            FROM booking_charges
            WHERE status = 'draft' AND doc_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR branch_id = @branchId)
            UNION ALL
            SELECT 'draft_executions', COUNT(DISTINCT be.id)::int,
                   COALESCE(SUM(COALESCE(el.net_amount, el.total_amount, 0)), 0)
            FROM booking_executions be
            LEFT JOIN booking_execution_lines el ON el.execution_id = be.id
            WHERE be.status = 'draft' AND NOT be.is_reversed
              AND be.execution_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR be.branch_id = @branchId)
            UNION ALL
            SELECT 'pending_leaves', COUNT(*)::int, COALESCE(SUM(lr.days), 0)
            FROM leave_requests lr
            JOIN employees e ON e.id = lr.employee_id
            WHERE lower(lr.status) IN ('draft', 'pending')
              AND lr.from_date <= @to AND lr.to_date >= @from
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId OR e.branch_id IS NULL)
            """, new
        {
            branchId = run.BranchId, from = run.VariablesFrom, to = run.VariablesTo
        }, ct);

    public async Task<decimal> CommissionCollectionToleranceAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<decimal?>(new CommandDefinition(
            "SELECT collection_tolerance FROM payroll_commission_settings WHERE id = 1",
            cancellationToken: ct)) ?? 0m;
    }
}
