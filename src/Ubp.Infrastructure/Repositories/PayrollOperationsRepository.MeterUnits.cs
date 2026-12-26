using Dapper;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// (0298) إجمالي وحدات العدّاد المنفذة للموظف في نافذة المتغيرات — أساس عمولة
/// البلصات. نفس شروط سطور عمولات التنفيذ بالحرف: التنفيذ مرحَّل وغير معكوس،
/// والسطر منسوب للموظف، وتاريخ التنفيذ داخل النافذة. قراءة فقط بلا أي كتابة.
/// </summary>
public sealed partial class PayrollOperationsRepository
{
    public async Task<decimal> MeterUnitsTotalAsync(Guid employeeId, DateOnly from, DateOnly to,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(el.meter_units), 0)
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            WHERE el.employee_id = @employeeId
              AND be.status = 'posted'
              AND NOT be.is_reversed
              -- عكسي تصحيح جهاز الجلسة (معدّله على جهاز آخر) لا يسترد عمولة:
              -- المعدّل وحده يمثل الجلسة بتاريخها الأصلي، فلا تتغير عمولتها.
              AND NOT (be.execution_type = 'REVERSAL' AND EXISTS (
                    SELECT 1 FROM booking_executions adj
                    JOIN booking_execution_lines al ON al.execution_id = adj.id
                    WHERE adj.parent_execution_id = be.parent_execution_id
                      AND adj.execution_type = 'ADJUSTED'
                      AND al.metered_asset_id IS DISTINCT FROM el.metered_asset_id))
              AND be.execution_date BETWEEN @from AND @to
            """, new { employeeId, from, to }, cancellationToken: ct));
    }
}
