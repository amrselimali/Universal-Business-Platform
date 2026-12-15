using Dapper;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollOperationsRepository — جلسات الموظفين المستحقة الخصم (0301).</summary>
public sealed partial class PayrollOperationsRepository
{
    public async Task<IReadOnlyList<DueEmployeeSessionRow>> ListDueEmployeeSessionsAsync(
        Guid employeeId, DateOnly to, Guid? payrollRunId = null,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        // المرحّلة فقط: المسودة قيدها لم يصل للأستاذ بعد (اعتماد مراجعة
        // الشفت لم يحدث) فلا مديونية مسجلة تُخصم؛ وتدخل أول دورة بعد
        // ترحيلها لأن الشرط حتى نهاية الفترة لا داخلها فقط. المتبقي بعد
        // كل تسويات الجلسة عدا تسويات هذه الدورة نفسها (إعادة حسابها).
        var rows = await connection.QueryAsync<DueEmployeeSessionRow>(
            new CommandDefinition("""
                SELECT es.id AS SessionId, es.branch_id AS BranchId,
                       es.account_id AS DebitAccountId,
                       es.session_date AS SessionDate, es.doc_no AS DocNo,
                       es.item_name AS ItemName,
                       es.total_amount - COALESCE((
                           SELECT SUM(s.amount)
                           FROM employee_advance_settlements s
                           WHERE s.employee_session_id = es.id
                             AND (@payrollRunId::uuid IS NULL
                                  OR s.payroll_run_id IS DISTINCT FROM @payrollRunId)), 0)
                           AS DueAmount
                FROM employee_sessions es
                WHERE es.employee_id = @employeeId
                  AND es.status = 'posted'
                  AND es.session_date <= @to
                ORDER BY es.session_date, es.created_at, es.id
                """, new { employeeId, to, payrollRunId }, cancellationToken: ct));
        return rows.Where(x => x.DueAmount > 0).ToList();
    }
}
