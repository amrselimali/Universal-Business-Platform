using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// كل الموظفين الذين عليهم مستحق خصم في فترة الدورة — سلفة أو جلسة
/// موظف أو علاج أو جزاء — بلا أي قيد على ملف المرتبات أو الفرع أو
/// النشاط، حتى يظهر من ليس من موظفي المرتبات أصلاً في فحص غير
/// المحسوبين. قراءة فقط؛ المبلغ والتاريخ الدقيقان من قوائم المستحق
/// لكل موظف نفسها عند التنبيه.
/// </summary>
public sealed partial class PayrollOperationsRepository
{
    public async Task<IReadOnlyList<Employee>> ListEmployeesWithDueDeductionsAsync(
        DateOnly from, DateOnly to, Guid payrollRunId,
        CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<Employee>(new CommandDefinition("""
            WITH due_employees AS (
                SELECT a.employee_id
                FROM employee_advance_installments i
                JOIN employee_advances a ON a.id = i.advance_id
                WHERE a.status = 'posted'
                  AND i.superseded_at IS NULL AND i.status IN ('open', 'partial')
                  AND i.amount > i.paid_amount
                  AND i.due_date BETWEEN @from AND @to
                UNION
                SELECT es.employee_id
                FROM employee_sessions es
                WHERE es.status = 'posted' AND es.session_date <= @to
                  AND es.total_amount > COALESCE((
                      SELECT SUM(s.amount) FROM employee_advance_settlements s
                      WHERE s.employee_session_id = es.id
                        AND s.payroll_run_id IS DISTINCT FROM @payrollRunId), 0)
                UNION
                SELECT p.employee_id
                FROM employee_penalties p
                WHERE p.doc_date <= @to AND p.source_line_id IS NOT NULL
                  AND (
                    EXISTS (SELECT 1 FROM employee_penalty_installments i
                            WHERE i.penalty_id = p.id
                              AND i.superseded_at IS NULL
                              AND i.status IN ('open', 'partial')
                              AND i.amount > i.paid_amount
                              AND i.due_date BETWEEN @from AND @to)
                    OR (NOT EXISTS (SELECT 1 FROM employee_penalty_installments i
                                    WHERE i.penalty_id = p.id
                                      AND i.superseded_at IS NULL)
                        AND p.amount > COALESCE((
                            SELECT SUM(s.amount)
                            FROM employee_advance_settlements s
                            WHERE s.source_line_id = p.source_line_id), 0)))
                UNION
                SELECT s.employee_id
                FROM employee_advance_settlements s
                WHERE s.payroll_run_id = @payrollRunId AND s.origin = 'engine'
            )
            SELECT e.id AS Id, e.code AS Code, e.name_ar AS NameAr,
                   e.name_en AS NameEn, e.branch_id AS BranchId,
                   e.is_active AS IsActive
            FROM employees e
            JOIN due_employees d ON d.employee_id = e.id
            ORDER BY e.name_ar, e.code
            """, new { from, to, payrollRunId }, cancellationToken: ct));
        return rows.ToList();
    }
}
