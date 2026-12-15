using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>استعلامات أدلة تحققات 0304 (الجزء الثاني: 5–7) — قراءة فقط.</summary>
public sealed partial class PayrollValidationRepository
{
    /// <summary>
    /// 5) موظف مفعّل عنده بندا عمولة مختلفان يغطيان نفس التصنيف معاً
    /// (قاعدة تصنيف وقاعدة صنف داخله، أو قاعدتا صنفين بالتصنيف نفسه).
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> TwoCommissionItemsSameCategoryAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            WITH covering AS (
                SELECT cr.category_id,
                       COALESCE(cr.payroll_item_id, s.payroll_item_id) AS payroll_item_id
                FROM payroll_commission_category_rules cr
                LEFT JOIN payroll_commission_settings s ON s.id = 1
                WHERE cr.is_active AND NOT cr.is_excluded
                UNION
                SELECT i.category_id,
                       COALESCE(ir.payroll_item_id, s.payroll_item_id)
                FROM payroll_commission_item_rules ir
                JOIN items i ON i.id = ir.item_id AND i.category_id IS NOT NULL
                LEFT JOIN payroll_commission_settings s ON s.id = 1
                WHERE ir.is_active AND NOT ir.is_excluded)
            SELECT {EmpCols}, COUNT(DISTINCT cov.payroll_item_id)::int AS Count,
                   cat.name_ar || ': ' ||
                   string_agg(DISTINCT pi.name_ar, ' + ') AS Sample,
                   COALESCE(cat.name_en, cat.name_ar) || ': ' ||
                   string_agg(DISTINCT COALESCE(pi.name_en, pi.name_ar), ' + ')
                       AS SampleEn
            FROM covering cov
            JOIN item_categories cat ON cat.id = cov.category_id
            JOIN payroll_items pi ON pi.id = cov.payroll_item_id
            JOIN payroll_employee_items ei
                 ON ei.payroll_item_id = cov.payroll_item_id AND ei.is_active
            JOIN employees e ON e.id = ei.employee_id
            WHERE cov.payroll_item_id IS NOT NULL
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId OR e.branch_id IS NULL)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en, cat.name_ar, cat.name_en
            HAVING COUNT(DISTINCT cov.payroll_item_id) >= 2
            ORDER BY e.name_ar LIMIT 200
            """, new { branchId = run.BranchId, executorsOnly }, ct);

    /// <summary>
    /// 6) سجل موظف مكرر: نفس الكود بين الفروع، أو نفس الاسم أو التليفون
    /// أو الرقم القومي. التليفون والرقم القومي مقنّعان في العيّنة.
    /// </summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> DuplicateEmployeeRecordsAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync("""
            WITH people AS (
                SELECT e.id, e.code, e.name_ar, e.name_en, e.branch_id,
                       e.is_service_executor,
                       lower(btrim(e.code)) AS code_key,
                       regexp_replace(lower(btrim(e.name_ar)), '\s+', ' ', 'g')
                           AS name_key,
                       NULLIF(regexp_replace(COALESCE(e.phone, ''), '\D', '', 'g'), '')
                           AS phone_key,
                       NULLIF(btrim(COALESCE(p.national_id, '')), '') AS national_key
                FROM employees e
                LEFT JOIN payroll_employee_profiles p ON p.employee_id = e.id),
            dup AS (
                SELECT 'code' AS kind, code_key AS key_value FROM people
                WHERE code_key <> '' GROUP BY code_key
                HAVING COUNT(*) > 1 AND COUNT(DISTINCT branch_id) > 1
                UNION ALL
                SELECT 'name', name_key FROM people WHERE name_key <> ''
                GROUP BY name_key HAVING COUNT(*) > 1
                UNION ALL
                SELECT 'phone', phone_key FROM people WHERE phone_key IS NOT NULL
                GROUP BY phone_key HAVING COUNT(*) > 1
                UNION ALL
                SELECT 'national', national_key FROM people
                WHERE national_key IS NOT NULL
                GROUP BY national_key HAVING COUNT(*) > 1)
            SELECT (array_agg(pe.id ORDER BY pe.code))[1] AS EmployeeId,
                   (array_agg(pe.code ORDER BY pe.code))[1] AS EmployeeCode,
                   (array_agg(pe.name_ar ORDER BY pe.code))[1] AS EmployeeNameAr,
                   (array_agg(pe.name_en ORDER BY pe.code))[1] AS EmployeeNameEn,
                   COUNT(*)::int AS Count, d.kind AS Reason,
                   CASE d.kind
                     WHEN 'code' THEN d.key_value
                     WHEN 'name' THEN (array_agg(pe.name_ar ORDER BY pe.code))[1]
                     ELSE left(d.key_value, 3) || '***' || right(d.key_value, 2)
                   END || ' — ' ||
                   string_agg(pe.name_ar || ' (' ||
                       COALESCE(b.name_ar, 'بلا فرع') || ')', '، '
                       ORDER BY pe.code) AS Sample,
                   CASE d.kind
                     WHEN 'code' THEN d.key_value
                     WHEN 'name' THEN COALESCE(
                         (array_agg(pe.name_en ORDER BY pe.code))[1],
                         (array_agg(pe.name_ar ORDER BY pe.code))[1])
                     ELSE left(d.key_value, 3) || '***' || right(d.key_value, 2)
                   END || ' — ' ||
                   string_agg(COALESCE(pe.name_en, pe.name_ar) || ' (' ||
                       COALESCE(b.name_en, b.name_ar, 'no branch') || ')', ', '
                       ORDER BY pe.code) AS SampleEn
            FROM dup d
            JOIN people pe ON (d.kind = 'code' AND pe.code_key = d.key_value)
                           OR (d.kind = 'name' AND pe.name_key = d.key_value)
                           OR (d.kind = 'phone' AND pe.phone_key = d.key_value)
                           OR (d.kind = 'national' AND pe.national_key = d.key_value)
            LEFT JOIN branches b ON b.id = pe.branch_id
            WHERE (@branchId::uuid IS NULL OR EXISTS (
                      SELECT 1 FROM people px
                      WHERE px.branch_id = @branchId AND (
                          (d.kind = 'code' AND px.code_key = d.key_value)
                       OR (d.kind = 'name' AND px.name_key = d.key_value)
                       OR (d.kind = 'phone' AND px.phone_key = d.key_value)
                       OR (d.kind = 'national' AND px.national_key = d.key_value))))
            GROUP BY d.kind, d.key_value
            HAVING NOT @executorsOnly OR bool_or(pe.is_service_executor)
            ORDER BY d.kind LIMIT 200
            """, new { branchId = run.BranchId, executorsOnly }, ct);

    /// <summary>7) تسوية مرتبات معتمدة بلا بند حتى نهاية فترة الدورة
    /// (داخل الفترة أو قبلها — بلا بند لا تدخل أي حساب أبداً).</summary>
    public Task<IReadOnlyList<PayrollCheckEvidenceRow>> ApprovedAdjustmentWithoutItemAsync(
        PayrollRun run, bool executorsOnly, CancellationToken ct = default) =>
        QueryRowsAsync($"""
            SELECT {EmpCols}, COUNT(*)::int AS Count,
                   COALESCE(SUM(a.amount), 0) AS Amount,
                   string_agg(to_char(a.effective_date, 'DD/MM/YYYY') ||
                       CASE WHEN btrim(COALESCE(a.reason, '')) = '' THEN ''
                            ELSE ' (' || a.reason || ')' END,
                       '، ' ORDER BY a.effective_date) AS Sample
            FROM payroll_adjustments a
            JOIN employees e ON e.id = a.employee_id
            WHERE a.payroll_item_id IS NULL
              AND a.effective_date <= @to
              AND (lower(a.status) = 'approved'
                   OR (lower(a.status) = 'calculated'
                       AND a.calculated_in_run_id = @runId))
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId OR e.branch_id IS NULL)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en
            ORDER BY e.name_ar LIMIT 200
            """, new
        {
            runId = run.Id, branchId = run.BranchId,
            from = run.VariablesFrom, to = run.VariablesTo, executorsOnly
        }, ct);
}
