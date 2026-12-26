using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// استعلامات أدلة تحققات 0304 (الجزء الأول: 1–7) — قراءة فقط على نتائج
/// الدورة وبيانات فترة متغيراتها وفرعها. كل صف دليل يحمل الاسم بالعربية
/// والإنجليزية والأرقام وعيّنة مفهومة، والخدمة تصيغ الرسالة بلغتين.
/// </summary>
public sealed partial class PayrollValidationRepository
{
    private const string EmpCols = """
        e.id AS EmployeeId, e.code AS EmployeeCode,
        e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn
        """;

    private async Task<IReadOnlyList<PayrollCheckEvidenceRow>> QueryRowsAsync(
        string sql, object parameters, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(
            new CommandDefinition(sql, parameters, cancellationToken: ct))).ToList();
    }

    /// <summary>1) تغيّر صافي الموظف عن الدورة السابقة بنسبة أو مبلغ فوق الحد.</summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> NetChangeVsPreviousAsync(
        PayrollRun run, decimal percentLimit, decimal amountLimit,
        bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            WITH previous AS (
                SELECT id, salary_from, salary_to FROM payroll_runs
                WHERE id <> @runId AND branch_id IS NOT DISTINCT FROM @branchId
                  AND COALESCE(run_type, 'REGULAR') = 'REGULAR'
                  AND status IN ('calculated','needs_correction','under_review',
                                 'approved','posted','partially_paid','paid','closed')
                  AND salary_to < @salaryFrom
                ORDER BY salary_to DESC, created_at DESC LIMIT 1)
            SELECT {EmpCols}, 1 AS Count,
                   prev.net_amount AS Amount, cur.net_amount AS Amount2,
                   cur.net_amount - prev.net_amount AS Amount3,
                   CASE WHEN prev.net_amount <> 0
                        THEN ROUND(ABS(cur.net_amount - prev.net_amount)
                             / ABS(prev.net_amount) * 100, 1) ELSE 0 END AS Amount4,
                   to_char(p.salary_from, 'DD/MM/YYYY') || ' - ' ||
                   to_char(p.salary_to, 'DD/MM/YYYY') AS Sample
            FROM payroll_results cur
            JOIN previous p ON true
            JOIN payroll_results prev
                 ON prev.payroll_run_id = p.id AND prev.employee_id = cur.employee_id
            JOIN employees e ON e.id = cur.employee_id
            WHERE cur.payroll_run_id = @runId
              AND (NOT @executorsOnly OR e.is_service_executor)
              AND ((@percentLimit > 0 AND prev.net_amount <> 0
                    AND ABS(cur.net_amount - prev.net_amount)
                        > ABS(prev.net_amount) * @percentLimit / 100)
                   OR (@amountLimit > 0
                       AND ABS(cur.net_amount - prev.net_amount) > @amountLimit)
                   OR (@percentLimit > 0 AND prev.net_amount = 0
                       AND cur.net_amount <> 0))
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            runId = run.Id, branchId = run.BranchId, salaryFrom = run.SalaryFrom,
            percentLimit, amountLimit, executorsOnly
        }, ct);

    /// <summary>2) صافي أو إجمالي صفر لأي موظف محسوب (0305: بلا شرط
    /// حضور أو تنفيذ — الصفر الصامت نفسه هو الدليل، والنشاط في الرسالة).</summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> ZeroPayWithActivityAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            SELECT {EmpCols},
                   COALESCE(att.days, 0)::int AS Count,
                   r.gross_amount AS Amount, r.net_amount AS Amount2,
                   COALESCE(att.hours, 0) AS Amount3,
                   COALESCE(exe.lines, 0) AS Amount4,
                   COALESCE(exe.revenue, 0)::text AS Sample
            FROM payroll_results r
            JOIN employees e ON e.id = r.employee_id
            LEFT JOIN LATERAL (
                SELECT COUNT(DISTINCT work_date) AS days,
                       COALESCE(SUM(worked_hours), 0) AS hours
                FROM attendance_daily
                WHERE employee_id = e.id AND work_date BETWEEN @from AND @to
                  AND (worked_hours > 0 OR check_in IS NOT NULL)) att ON true
            LEFT JOIN LATERAL (
                SELECT COUNT(*) AS lines,
                       COALESCE(SUM(COALESCE(el.net_amount, el.total_amount, 0)), 0)
                           AS revenue
                FROM booking_execution_lines el
                JOIN booking_executions be ON be.id = el.execution_id
                WHERE el.employee_id = e.id AND be.status = 'posted'
                  AND NOT be.is_reversed
                  AND be.execution_date BETWEEN @from AND @to) exe ON true
            WHERE r.payroll_run_id = @runId
              AND (r.gross_amount = 0 OR r.net_amount = 0)
              AND (NOT @executorsOnly OR e.is_service_executor)
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            runId = run.Id, branchId = run.BranchId,
            from = run.VariablesFrom, to = run.VariablesTo, executorsOnly
        }, ct);

    /// <summary>3) ساعات يوم شاذة فوق الحد المضبوط من الشاشة.</summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> AbnormalDayHoursAsync(
        PayrollRun run, decimal maxHours, bool executorsOnly,
        CancellationToken ct = default) =>
        QueryRowsAsync($"""
            SELECT {EmpCols}, COUNT(*)::int AS Count,
                   MAX(d.worked_hours) AS Amount,
                   string_agg(to_char(d.work_date, 'DD/MM/YYYY') || ' (' ||
                              TRIM(to_char(d.worked_hours, 'FM999990.##')) || ')',
                              '، ' ORDER BY d.work_date) AS Sample
            FROM attendance_daily d
            JOIN employees e ON e.id = d.employee_id
            WHERE d.work_date BETWEEN @from AND @to AND d.worked_hours > @maxHours
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            branchId = run.BranchId, from = run.VariablesFrom, to = run.VariablesTo,
            maxHours, executorsOnly
        }, ct);

    /// <summary>
    /// 4) جلسة منفذة بلا عمولة محسوبة، مصنّفة بالسبب: محرك معطّل/بند غير
    /// مفعّل للموظف/لم تُحسب بعد/بلا قاعدة/غير محصّلة/مستبعدة/عمولة صفر.
    /// جلسة بوحدات عدّاد لموظف له بند بلصات مفعّل (معادلة METER_UNITS_TOTAL)
    /// مستثناة: يتحاسب بالبلص لا بالإيراد فليست ملحوظة.
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> ExecutedWithoutCommissionAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            WITH RECURSIVE commission_items AS (
                SELECT payroll_item_id AS item_id FROM payroll_commission_settings
                WHERE id = 1 AND payroll_item_id IS NOT NULL
                UNION SELECT payroll_item_id FROM payroll_commission_item_rules
                WHERE payroll_item_id IS NOT NULL
                UNION SELECT payroll_item_id FROM payroll_commission_category_rules
                WHERE payroll_item_id IS NOT NULL),
            pulse_formulas AS (
                SELECT code FROM payroll_formulas
                WHERE is_active AND expression ILIKE '%METER_UNITS_TOTAL%'
                UNION
                SELECT f.code FROM payroll_formulas f
                JOIN pulse_formulas pf
                  ON f.expression ~* ('\y' || pf.code || '\y')
                WHERE f.is_active),
            classified AS (
                SELECT el.employee_id, el.item_id, be.execution_date,
                       COALESCE(el.net_amount, el.total_amount, 0) AS revenue,
                       CASE
                         WHEN ce.status = 'held_unlisted' THEN 'no_rule'
                         WHEN ce.status = 'held_uncollected' THEN 'uncollected'
                         WHEN ce.status = 'excluded' THEN 'excluded'
                         WHEN ce.status = 'included' AND ce.amount = 0
                              THEN 'zero_amount'
                         WHEN ce.status = 'included' THEN 'item_not_activated'
                         WHEN NOT COALESCE(s.is_enabled, false)
                              OR s.payroll_item_id IS NULL THEN 'engine_off'
                         WHEN NOT EXISTS (SELECT 1 FROM payroll_employee_items ei
                              JOIN commission_items ci
                                   ON ci.item_id = ei.payroll_item_id
                              WHERE ei.employee_id = el.employee_id AND ei.is_active)
                              THEN 'item_not_activated'
                         ELSE 'not_evaluated' END AS reason
                FROM booking_execution_lines el
                JOIN booking_executions be ON be.id = el.execution_id
                JOIN employees e ON e.id = el.employee_id
                LEFT JOIN payroll_commission_entries ce
                       ON ce.execution_line_id = el.id
                LEFT JOIN payroll_commission_settings s ON s.id = 1
                WHERE be.status = 'posted' AND NOT be.is_reversed
                  -- عكسي تصحيح جهاز الجلسة (معدّله على جهاز آخر) لا يسترد عمولة:
                  -- المعدّل وحده يمثل الجلسة بتاريخها الأصلي، فلا تتغير عمولتها.
                  AND NOT (be.execution_type = 'REVERSAL' AND EXISTS (
                        SELECT 1 FROM booking_executions adj
                        JOIN booking_execution_lines al ON al.execution_id = adj.id
                        WHERE adj.parent_execution_id = be.parent_execution_id
                          AND adj.execution_type = 'ADJUSTED'
                          AND al.metered_asset_id IS DISTINCT FROM el.metered_asset_id))
                  AND be.execution_date BETWEEN @from AND @to
                  AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                       OR e.branch_id IS NULL)
                  AND (NOT @executorsOnly OR e.is_service_executor)
                  AND (ce.id IS NULL OR NOT (ce.status = 'included' AND ce.amount > 0 AND EXISTS (
                      SELECT 1 FROM payroll_employee_items ei
                      WHERE ei.employee_id = el.employee_id AND ei.is_active
                        AND ei.payroll_item_id = COALESCE(ce.payroll_item_id,
                                                          s.payroll_item_id))))
                  AND NOT (COALESCE(el.meter_units, 0) > 0 AND EXISTS (
                      SELECT 1 FROM payroll_employee_items ei
                      JOIN payroll_item_policies p
                        ON p.payroll_item_id = ei.payroll_item_id
                       AND p.is_active AND p.method = 'formula'
                       AND p.effective_from <= be.execution_date
                       AND (p.effective_to IS NULL
                            OR p.effective_to >= be.execution_date)
                      JOIN pulse_formulas pf ON pf.code = p.formula_code
                      WHERE ei.employee_id = el.employee_id AND ei.is_active)))
            SELECT {EmpCols}, COUNT(*)::int AS Count,
                   COALESCE(SUM(c.revenue), 0) AS Amount, c.reason AS Reason,
                   string_agg(DISTINCT i.name_ar, '، ') AS Sample,
                   string_agg(DISTINCT COALESCE(i.name_en, i.name_ar), ', ')
                       AS SampleEn
            FROM classified c
            JOIN employees e ON e.id = c.employee_id
            JOIN items i ON i.id = c.item_id
            GROUP BY e.id, e.code, e.name_ar, e.name_en, c.reason
            ORDER BY e.name_ar, c.reason LIMIT 200
            """, new
        {
            branchId = run.BranchId, from = run.VariablesFrom, to = run.VariablesTo,
            executorsOnly
        }, ct);
}
