using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// استعلامات سد ثقوب الفحوصات (0305) — قراءة فقط، وبنفس نطاق الحساب:
/// فترة المتغيرات مقصوصة عند لحظة القطع، وفرع الموظف لا فرع التنفيذ،
/// وبلا قصر على الموظفين النشطين وحدهم حيث السجل نفسه هو الدليل.
/// </summary>
public sealed partial class PayrollValidationRepository
{
    private static DateOnly CutoffTo(PayrollRun run) =>
        PayrollWindow.ClampTo(run.VariablesFrom, run.VariablesTo, run.CutoffAt);

    /// <summary>أيام حضور غير معتمدة (خام/معالجة) دخلت الحساب كالمعتمدة.</summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> UnapprovedAttendanceDaysAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            SELECT {EmpCols}, COUNT(*)::int AS Count,
                   COALESCE(SUM(d.worked_hours), 0) AS Amount,
                   COUNT(*) FILTER (WHERE lower(d.status) = 'raw')::int AS Amount2,
                   COUNT(*) FILTER (WHERE lower(d.status) = 'processed')::int AS Amount3,
                   string_agg(to_char(d.work_date, 'DD/MM/YYYY'), '، '
                       ORDER BY d.work_date) AS Sample
            FROM attendance_daily d
            JOIN employees e ON e.id = d.employee_id
            WHERE d.work_date BETWEEN @from AND @to
              AND lower(d.status) <> 'approved'
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                   OR e.branch_id IS NULL)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            branchId = run.BranchId, from = run.VariablesFrom, to = CutoffTo(run),
            executorsOnly
        }, ct);

    /// <summary>
    /// تسوية معتمدة لم تدخل الدورة: بندها غير مفعّل للموظف المحسوب، أو
    /// تاريخها بعد لحظة القطع داخل فترة المتغيرات فتجاهلها الحساب.
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> ApprovedAdjustmentNotAppliedAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            WITH classified AS (
                SELECT a.employee_id, a.amount, a.effective_date, pi.name_ar,
                       COALESCE(pi.name_en, pi.name_ar) AS name_en,
                       CASE WHEN a.effective_date > @cutoffTo
                            THEN 'after_cutoff' ELSE 'item_not_activated' END
                           AS reason
                FROM payroll_adjustments a
                JOIN employees e ON e.id = a.employee_id
                JOIN payroll_items pi ON pi.id = a.payroll_item_id
                WHERE lower(a.status) = 'approved'
                  AND a.effective_date BETWEEN @from AND @to
                  AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                       OR e.branch_id IS NULL)
                  AND (NOT @executorsOnly OR e.is_service_executor)
                  AND ((a.effective_date > @cutoffTo)
                       OR (EXISTS (SELECT 1 FROM payroll_results r
                                   WHERE r.payroll_run_id = @runId
                                     AND r.employee_id = a.employee_id)
                           AND NOT EXISTS (
                               SELECT 1 FROM payroll_employee_items ei
                               WHERE ei.employee_id = a.employee_id
                                 AND ei.payroll_item_id = a.payroll_item_id
                                 AND ei.is_active))))
            SELECT {EmpCols}, COUNT(*)::int AS Count,
                   COALESCE(SUM(c.amount), 0) AS Amount, c.reason AS Reason,
                   string_agg(c.name_ar || ' ' ||
                       to_char(c.effective_date, 'DD/MM/YYYY') || ' (' ||
                       TRIM(to_char(c.amount, 'FM999999990.00')) || ')', '، '
                       ORDER BY c.effective_date) AS Sample,
                   string_agg(c.name_en || ' ' ||
                       to_char(c.effective_date, 'DD/MM/YYYY') || ' (' ||
                       TRIM(to_char(c.amount, 'FM999999990.00')) || ')', ', '
                       ORDER BY c.effective_date) AS SampleEn
            FROM classified c
            JOIN employees e ON e.id = c.employee_id
            GROUP BY e.id, e.code, e.name_ar, e.name_en, c.reason
            ORDER BY e.name_ar, c.reason LIMIT 200
            """, new
        {
            runId = run.Id, branchId = run.BranchId, from = run.VariablesFrom,
            to = run.VariablesToBeforeCutoff ?? run.VariablesTo,
            cutoffTo = CutoffTo(run), executorsOnly
        }, ct);

    /// <summary>وحدات عدّاد على تنفيذ غير مرحَّل: لا تدخل عمولة البلصات.</summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> UnpostedMeterUnitsAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            SELECT {EmpCols}, COUNT(*)::int AS Count,
                   COALESCE(SUM(el.meter_units), 0) AS Amount,
                   string_agg(i.name_ar || ' ' ||
                       to_char(be.execution_date, 'DD/MM/YYYY') || ' (' ||
                       TRIM(to_char(el.meter_units, 'FM999999990.##')) || ')',
                       '، ' ORDER BY be.execution_date) AS Sample,
                   string_agg(COALESCE(i.name_en, i.name_ar) || ' ' ||
                       to_char(be.execution_date, 'DD/MM/YYYY') || ' (' ||
                       TRIM(to_char(el.meter_units, 'FM999999990.##')) || ')',
                       ', ' ORDER BY be.execution_date) AS SampleEn
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            JOIN employees e ON e.id = el.employee_id
            JOIN items i ON i.id = el.item_id
            WHERE be.status <> 'posted' AND NOT be.is_reversed
              AND COALESCE(el.meter_units, 0) > 0
              AND be.execution_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                   OR e.branch_id IS NULL)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            branchId = run.BranchId, from = run.VariablesFrom, to = CutoffTo(run),
            executorsOnly
        }, ct);

    /// <summary>
    /// تنفيذ مرحَّل على صنف أو تصنيف له قاعدة عمولة سارية غير مستبعدة،
    /// ومع ذلك لا سطر له في دفتر العمولات إطلاقاً. جلسة البلصات لموظف
    /// يتحاسب بالبلص مستثناة كما في ملحوظة عمولة الإيراد.
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> ExecutionRuleWithoutEntryAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            WITH RECURSIVE pulse_formulas AS (
                SELECT code FROM payroll_formulas
                WHERE is_active AND expression ILIKE '%METER_UNITS_TOTAL%'
                UNION
                SELECT f.code FROM payroll_formulas f
                JOIN pulse_formulas pf
                  ON f.expression ~* ('\y' || pf.code || '\y')
                WHERE f.is_active)
            SELECT {EmpCols}, COUNT(*)::int AS Count,
                   COALESCE(SUM(COALESCE(el.net_amount, el.total_amount, 0)), 0)
                       AS Amount,
                   string_agg(i.name_ar || ' ' ||
                       to_char(be.execution_date, 'DD/MM/YYYY'), '، '
                       ORDER BY be.execution_date) AS Sample,
                   string_agg(COALESCE(i.name_en, i.name_ar) || ' ' ||
                       to_char(be.execution_date, 'DD/MM/YYYY'), ', '
                       ORDER BY be.execution_date) AS SampleEn
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            JOIN employees e ON e.id = el.employee_id
            JOIN items i ON i.id = el.item_id
            WHERE be.status = 'posted' AND NOT be.is_reversed
              AND be.execution_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                   OR e.branch_id IS NULL)
              AND (NOT @executorsOnly OR e.is_service_executor)
              AND NOT EXISTS (SELECT 1 FROM payroll_commission_entries ce
                              WHERE ce.execution_line_id = el.id)
              AND NOT EXISTS (SELECT 1 FROM payroll_commission_item_rules x
                              WHERE x.item_id = el.item_id AND x.is_active
                                AND x.is_excluded)
              AND (EXISTS (SELECT 1 FROM payroll_commission_item_rules ir
                           WHERE ir.item_id = el.item_id AND ir.is_active
                             AND NOT ir.is_excluded)
                   OR EXISTS (SELECT 1 FROM payroll_commission_category_rules cr
                              WHERE cr.category_id = i.category_id
                                AND cr.is_active AND NOT cr.is_excluded
                                AND cr.effective_from <= be.execution_date))
              AND NOT (COALESCE(el.meter_units, 0) > 0 AND EXISTS (
                      SELECT 1 FROM payroll_employee_items ei
                      JOIN payroll_item_policies p
                        ON p.payroll_item_id = ei.payroll_item_id
                       AND p.is_active AND p.method = 'formula'
                       AND p.effective_from <= be.execution_date
                       AND (p.effective_to IS NULL
                            OR p.effective_to >= be.execution_date)
                      JOIN pulse_formulas pf ON pf.code = p.formula_code
                      WHERE ei.employee_id = el.employee_id AND ei.is_active))
            GROUP BY e.id, e.code, e.name_ar, e.name_en
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            branchId = run.BranchId, from = run.VariablesFrom, to = CutoffTo(run),
            executorsOnly
        }, ct);

    /// <summary>
    /// سجلات قبل فترة الدورة لا تغطيها أي دورة مرتبات: تسويات معتمدة لم
    /// تُحسب قط، وعمولات معلّقة، وأيام حضور، وسطور تنفيذ مرحَّلة،
    /// وتاريخها خارج نوافذ متغيرات كل الدورات
    /// غير الملغاة لفرعها — تقرير بما لن يفحصه أحد إن لم يُنتبه له.
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> RecordsWithoutCoveringRunAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            WITH uncovered AS (
                SELECT a.employee_id, 'approved_adjustment' AS kind,
                       a.effective_date AS record_date, a.amount
                FROM payroll_adjustments a
                JOIN employees e ON e.id = a.employee_id
                WHERE lower(a.status) = 'approved'
                  AND a.effective_date < @from
                  AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                       OR e.branch_id IS NULL)
                  AND (NOT @executorsOnly OR e.is_service_executor)
                  AND NOT EXISTS (SELECT 1 FROM payroll_runs r
                      WHERE r.status <> 'cancelled'
                        AND COALESCE(r.run_type, 'REGULAR') = 'REGULAR'
                        AND (r.branch_id IS NULL OR e.branch_id IS NULL
                             OR r.branch_id = e.branch_id)
                        AND a.effective_date
                            BETWEEN r.variables_from AND r.variables_to)
                UNION ALL
                SELECT ce.employee_id, 'held_commission', ce.execution_date,
                       ce.amount
                FROM payroll_commission_entries ce
                JOIN employees e ON e.id = ce.employee_id
                WHERE ce.status IN ('held_unlisted', 'held_uncollected')
                  AND ce.execution_date < @from
                  AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                       OR e.branch_id IS NULL)
                  AND (NOT @executorsOnly OR e.is_service_executor)
                  AND NOT EXISTS (SELECT 1 FROM payroll_runs r
                      WHERE r.status <> 'cancelled'
                        AND COALESCE(r.run_type, 'REGULAR') = 'REGULAR'
                        AND (r.branch_id IS NULL OR e.branch_id IS NULL
                             OR r.branch_id = e.branch_id)
                        AND ce.execution_date
                            BETWEEN r.variables_from AND r.variables_to)
                UNION ALL
                SELECT d.employee_id, 'attendance_day', d.work_date,
                       COALESCE(d.worked_hours, 0)
                FROM attendance_daily d
                JOIN employees e ON e.id = d.employee_id
                WHERE d.work_date < @from
                  AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                       OR e.branch_id IS NULL)
                  AND (NOT @executorsOnly OR e.is_service_executor)
                  AND NOT EXISTS (SELECT 1 FROM payroll_runs r
                      WHERE r.status <> 'cancelled'
                        AND COALESCE(r.run_type, 'REGULAR') = 'REGULAR'
                        AND (r.branch_id IS NULL OR e.branch_id IS NULL
                             OR r.branch_id = e.branch_id)
                        AND d.work_date
                            BETWEEN r.variables_from AND r.variables_to)
                UNION ALL
                SELECT el.employee_id, 'execution_line', be.execution_date,
                       COALESCE(el.net_amount, el.total_amount, 0)
                FROM booking_execution_lines el
                JOIN booking_executions be ON be.id = el.execution_id
                JOIN employees e ON e.id = el.employee_id
                WHERE be.status = 'posted' AND NOT be.is_reversed
                  AND be.execution_date < @from
                  AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                       OR e.branch_id IS NULL)
                  AND (NOT @executorsOnly OR e.is_service_executor)
                  AND NOT EXISTS (SELECT 1 FROM payroll_runs r
                      WHERE r.status <> 'cancelled'
                        AND COALESCE(r.run_type, 'REGULAR') = 'REGULAR'
                        AND (r.branch_id IS NULL OR e.branch_id IS NULL
                             OR r.branch_id = e.branch_id)
                        AND be.execution_date
                            BETWEEN r.variables_from AND r.variables_to))
            SELECT {EmpCols}, COUNT(*)::int AS Count,
                   COALESCE(SUM(u.amount), 0) AS Amount, u.kind AS Reason,
                   string_agg(to_char(u.record_date, 'DD/MM/YYYY') || ' (' ||
                       TRIM(to_char(u.amount, 'FM999999990.00')) || ')', '، '
                       ORDER BY u.record_date) AS Sample
            FROM uncovered u
            JOIN employees e ON e.id = u.employee_id
            GROUP BY e.id, e.code, e.name_ar, e.name_en, u.kind
            ORDER BY e.name_ar, u.kind LIMIT 200
            """, new
        {
            branchId = run.BranchId, from = run.VariablesFrom, executorsOnly
        }, ct);

    public async Task<IReadOnlyList<Guid>> RunGroupEmployeeIdsAsync(Guid groupId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT employee_id FROM payroll_employee_profiles
            WHERE payroll_group_id = @groupId
            """, new { groupId }, cancellationToken: ct))).ToList();
    }
}
