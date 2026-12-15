using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>استعلامات أدلة تحققات 0304 (الجزء الثالث: 8–11) — قراءة فقط.</summary>
public sealed partial class PayrollValidationRepository
{
    /// <summary>
    /// 8) تسوية دخلت حساب أكثر من دورة (من سجل تدقيقها، بلا الدورات
    /// الملغاة أو التي أُرجعت منها التسوية لمسودة)، وتمس الدورة الحالية.
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> AdjustmentInMultipleRunsAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            WITH calculated AS (
                SELECT DISTINCT au.adjustment_id, au.payroll_run_id
                FROM payroll_adjustment_audit au
                JOIN payroll_runs r ON r.id = au.payroll_run_id
                WHERE au.action = 'calculated' AND au.payroll_run_id IS NOT NULL
                  AND r.status <> 'cancelled'
                  AND NOT EXISTS (SELECT 1 FROM payroll_adjustment_audit back
                      WHERE back.adjustment_id = au.adjustment_id
                        AND back.payroll_run_id = au.payroll_run_id
                        AND back.action = 'returned_to_draft'))
            SELECT {EmpCols}, COUNT(DISTINCT c.payroll_run_id)::int AS Count,
                   a.amount AS Amount,
                   to_char(a.effective_date, 'DD/MM/YYYY') ||
                   CASE WHEN pi.name_ar IS NULL THEN ''
                        ELSE ' — ' || pi.name_ar END ||
                   CASE WHEN btrim(COALESCE(a.reason, '')) = '' THEN ''
                        ELSE ' (' || a.reason || ')' END ||
                   ' — ' || string_agg(
                       to_char(r.salary_from, 'DD/MM/YYYY') || ' - ' ||
                       to_char(r.salary_to, 'DD/MM/YYYY'), '، '
                       ORDER BY r.salary_from) AS Sample,
                   to_char(a.effective_date, 'DD/MM/YYYY') ||
                   CASE WHEN pi.name_ar IS NULL THEN ''
                        ELSE ' — ' || COALESCE(pi.name_en, pi.name_ar) END ||
                   ' — ' || string_agg(
                       to_char(r.salary_from, 'DD/MM/YYYY') || ' - ' ||
                       to_char(r.salary_to, 'DD/MM/YYYY'), ', '
                       ORDER BY r.salary_from) AS SampleEn
            FROM calculated c
            JOIN payroll_adjustments a ON a.id = c.adjustment_id
            JOIN payroll_runs r ON r.id = c.payroll_run_id
            JOIN employees e ON e.id = a.employee_id
            LEFT JOIN payroll_items pi ON pi.id = a.payroll_item_id
            WHERE EXISTS (SELECT 1 FROM calculated mine
                          WHERE mine.adjustment_id = a.id
                            AND mine.payroll_run_id = @runId)
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en, a.id, a.amount,
                     a.effective_date, a.reason, pi.name_ar, pi.name_en
            HAVING COUNT(DISTINCT c.payroll_run_id) > 1
            ORDER BY e.name_ar LIMIT 200
            """, new { runId = run.Id, branchId = run.BranchId, executorsOnly }, ct);

    /// <summary>
    /// 9) عمولة محسوبة في هذه الدورة على حجز لم يُحصَّل بالكامل بعد
    /// (المتبقي على الحجز فوق سماح التحصيل المضبوط).
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> CommissionOnUncollectedAsync(
        PayrollRun run, decimal tolerance, bool executorsOnly,
        CancellationToken ct = default) =>
        QueryRowsAsync($"""
            WITH per_booking AS (
                SELECT ce.employee_id, ce.booking_id,
                       COUNT(*)::int AS lines,
                       SUM(ce.amount) AS commission,
                       GREATEST(b.total_amount - b.deposit_amount
                           - COALESCE(p.paid_amount, 0) - b.settled_amount, 0)
                           AS remaining,
                       b.doc_no
                FROM payroll_commission_entries ce
                JOIN bookings b ON b.id = ce.booking_id
                JOIN employees e ON e.id = ce.employee_id
                LEFT JOIN (SELECT booking_id, SUM(amount) AS paid_amount
                           FROM booking_payments GROUP BY booking_id) p
                       ON p.booking_id = b.id
                WHERE ce.status = 'included' AND ce.payroll_run_id = @runId
                  AND ce.amount > 0
                  AND (@branchId::uuid IS NULL OR ce.branch_id = @branchId)
                  AND (NOT @executorsOnly OR e.is_service_executor)
                GROUP BY ce.employee_id, ce.booking_id, b.total_amount,
                         b.deposit_amount, b.settled_amount, p.paid_amount, b.doc_no
                HAVING GREATEST(b.total_amount - b.deposit_amount
                           - COALESCE(p.paid_amount, 0) - b.settled_amount, 0)
                       > @tolerance)
            SELECT {EmpCols}, SUM(pb.lines)::int AS Count,
                   SUM(pb.commission) AS Amount, SUM(pb.remaining) AS Amount2,
                   string_agg(COALESCE(pb.doc_no, 'حجز') || ' (' ||
                       TRIM(to_char(pb.remaining, 'FM999999990.00')) || ')',
                       '، ') AS Sample,
                   string_agg(COALESCE(pb.doc_no, 'booking') || ' (' ||
                       TRIM(to_char(pb.remaining, 'FM999999990.00')) || ')',
                       ', ') AS SampleEn
            FROM per_booking pb
            JOIN employees e ON e.id = pb.employee_id
            GROUP BY e.id, e.code, e.name_ar, e.name_en
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            runId = run.Id, branchId = run.BranchId, tolerance, executorsOnly
        }, ct);

    /// <summary>
    /// 10) عمولة عدّت الحد الأقصى المضبوط لقاعدتها (مراقبة): نقارن قيمة
    /// العمولة قبل الحد بالحد المحسوب المحفوظين في دفتر العمولات.
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> CommissionOverCapAsync(
        PayrollRun run, decimal minExcess, bool executorsOnly,
        CancellationToken ct = default) =>
        QueryRowsAsync($"""
            SELECT {EmpCols}, COUNT(*)::int AS Count,
                   SUM(ce.uncapped_amount) AS Amount,
                   SUM(ce.max_amount) AS Amount2,
                   SUM(ce.amount) AS Amount3,
                   SUM(ce.uncapped_amount - ce.max_amount) AS Amount4,
                   string_agg(i.name_ar || ' ' ||
                       to_char(ce.execution_date, 'DD/MM/YYYY') || ' (' ||
                       TRIM(to_char(ce.max_percent_of_revenue, 'FM999990.##')) ||
                       '٪ من الإيراد)', '، '
                       ORDER BY ce.execution_date) AS Sample,
                   string_agg(COALESCE(i.name_en, i.name_ar) || ' ' ||
                       to_char(ce.execution_date, 'DD/MM/YYYY') || ' (' ||
                       TRIM(to_char(ce.max_percent_of_revenue, 'FM999990.##')) ||
                       '% of revenue)', ', '
                       ORDER BY ce.execution_date) AS SampleEn
            FROM payroll_commission_entries ce
            JOIN employees e ON e.id = ce.employee_id
            JOIN items i ON i.id = ce.item_id
            WHERE ce.status = 'included' AND ce.payroll_run_id = @runId
              AND ce.max_amount IS NOT NULL AND ce.uncapped_amount IS NOT NULL
              AND ce.uncapped_amount - ce.max_amount > @minExcess
              AND (@branchId::uuid IS NULL OR ce.branch_id = @branchId)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            runId = run.Id, branchId = run.BranchId, minExcess, executorsOnly
        }, ct);

    /// <summary>
    /// 11) قسط سلفة مستحق (داخل الفترة أو متأخر قبلها) لموظف محسوب في
    /// الدورة ولم يدخل خصمها: لا استهلاك له في هذه الدورة وباقٍ مفتوح.
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> DueInstallmentNotInRunAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            SELECT {EmpCols}, COUNT(*)::int AS Count,
                   SUM(LEAST(i.amount - i.paid_amount,
                       GREATEST(a.amount - COALESCE(settled.total, 0), 0)))
                       AS Amount,
                   string_agg(to_char(i.due_date, 'DD/MM/YYYY') || ' (' ||
                       TRIM(to_char(LEAST(i.amount - i.paid_amount,
                           GREATEST(a.amount - COALESCE(settled.total, 0), 0)),
                           'FM999999990.00')) || ')', '، '
                       ORDER BY i.due_date) AS Sample
            FROM employee_advance_installments i
            JOIN employee_advances a ON a.id = i.advance_id
            JOIN employees e ON e.id = a.employee_id
            JOIN payroll_results r
                 ON r.payroll_run_id = @runId AND r.employee_id = e.id
            LEFT JOIN (SELECT advance_id, SUM(amount) AS total
                       FROM employee_advance_settlements
                       GROUP BY advance_id) settled
                   ON settled.advance_id = a.id
            WHERE a.status = 'posted' AND i.superseded_at IS NULL
              AND i.status IN ('open', 'partial')
              AND i.amount - i.paid_amount > 0
              AND i.due_date <= @to
              AND GREATEST(a.amount - COALESCE(settled.total, 0), 0) > 0
              AND NOT EXISTS (SELECT 1 FROM employee_advance_settlements s
                  WHERE s.payroll_run_id = @runId AND s.origin = 'engine'
                    AND s.installment_id = i.id)
              AND (@branchId::uuid IS NULL OR a.branch_id = @branchId)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            runId = run.Id, branchId = run.BranchId, to = run.VariablesTo,
            executorsOnly
        }, ct);
}
