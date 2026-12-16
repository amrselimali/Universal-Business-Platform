using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تحقق 0307 — كمية منفذة لتصنيف أصناف محدد عدّت الرقم المحدد:
/// قراءة فقط على تنفيذ مرحَّل غير معكوس داخل فترة متغيرات الدورة
/// (مقصوصة عند القطع في الخدمة) وفرع الموظف كما بقية الفحوصات،
/// والتصنيف يشمل تصنيفاته الفرعية. النتيجة لكل موظف تجاوز رقمه.
/// </summary>
public sealed partial class PayrollValidationRepository
{
    public async Task<IReadOnlyList<PayrollCheckEvidenceRow>>
        ExecutedQuantityCategoryOverLimitAsync(PayrollRun run, Guid categoryId,
            decimal limit, bool executorsOnly, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(
            new CommandDefinition("""
            WITH RECURSIVE category_tree AS (
                SELECT id, name_ar, name_en FROM item_categories
                WHERE id = @categoryId
                UNION ALL
                SELECT c.id, c.name_ar, c.name_en FROM item_categories c
                JOIN category_tree t ON c.parent_id = t.id
            )
            SELECT e.id AS EmployeeId, e.code AS EmployeeCode,
                   e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                   COUNT(*)::int AS Count,
                   COALESCE(SUM(el.quantity), 0) AS Amount,
                   @limit AS Amount2,
                   (SELECT name_ar FROM category_tree
                    WHERE id = @categoryId) AS Sample,
                   (SELECT COALESCE(name_en, name_ar) FROM category_tree
                    WHERE id = @categoryId) AS SampleEn
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            JOIN items i ON i.id = el.item_id
            JOIN employees e ON e.id = el.employee_id
            WHERE be.status = 'posted' AND NOT be.is_reversed
              AND be.execution_date BETWEEN @from AND @to
              AND i.category_id IN (SELECT id FROM category_tree)
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                   OR e.branch_id IS NULL)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en
            HAVING COALESCE(SUM(el.quantity), 0) > @limit
            ORDER BY e.code LIMIT 200
            """, new
            {
                categoryId, limit, branchId = run.BranchId,
                from = run.VariablesFrom, to = run.VariablesTo, executorsOnly
            }, cancellationToken: ct))).ToList();
    }
}
