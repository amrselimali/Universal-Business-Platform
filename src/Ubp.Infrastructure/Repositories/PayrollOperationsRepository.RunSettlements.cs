using Dapper;

namespace Ubp.Infrastructure.Repositories;

/// <summary>تسوية يدوية «ضمن المرتب» مرتبطة بدورة وبند — تُجمع فوق مبلغ
/// بندها في احتساب تلك الدورة (حالة تسوية عداد هبة 68.27 على بند جزاءات).</summary>
public sealed record RunPayrollSettlementRow(Guid SettlementId, Guid PayrollItemId,
    decimal Amount, DateOnly SettleDate);

public sealed partial class PayrollOperationsRepository
{
    /// <summary>
    /// التسويات اليدوية «ضمن المرتب» المرتبطة بهذه الدورة والموظف وبند:
    /// origin='manual' فقط، فاستهلاك المحرك (origin='engine') لا يدخل هنا
    /// لأنه أصلاً خصم الأقساط/الجزاءات المستحقة — بلا ازدواج. المتبقي
    /// المستحق من قسط/جزاء يطرح كل التسويات أصلاً، فالمبلغ هنا هو الخصم
    /// الوحيد لهذه التسوية في الدورة.
    /// </summary>
    public async Task<IReadOnlyList<RunPayrollSettlementRow>> ListRunPayrollSettlementsAsync(
        Guid payrollRunId, Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<RunPayrollSettlementRow>(
            new CommandDefinition("""
                SELECT s.id AS SettlementId, s.payroll_item_id AS PayrollItemId,
                       s.amount AS Amount, s.settle_date AS SettleDate
                FROM employee_advance_settlements s
                WHERE s.payroll_run_id = @payrollRunId
                  AND s.employee_id = @employeeId
                  AND s.method = 'payroll' AND s.origin = 'manual'
                  AND s.payroll_item_id IS NOT NULL
                ORDER BY s.settle_date, s.id
                """, new { payrollRunId, employeeId }, cancellationToken: ct));
        return rows.ToList();
    }
}
