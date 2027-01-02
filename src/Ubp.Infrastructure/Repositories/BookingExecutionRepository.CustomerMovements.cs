using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class BookingExecutionRepository
{
    public async Task<IReadOnlyList<CustomerExecutionMovement>> ListCustomerExecutionsAsync(
        Guid customerId, IReadOnlyCollection<Guid> branchIds, int limit,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerExecutionMovement>(new CommandDefinition("""
            SELECT e.branch_id AS BranchId, e.doc_no AS DocNo,
                   e.execution_date AS ExecutionDate, b.doc_no AS BookingNo,
                   i.code AS ItemCode, i.name_ar AS ItemName,
                   emp.name_ar AS ExecutorName, el.quantity AS Quantity,
                   el.meter_units AS MeterUnits, e.status AS Status,
                   e.execution_type AS ExecutionType, e.is_reversed AS IsReversed
            FROM booking_executions e
            JOIN bookings b ON b.id = e.booking_id
            JOIN booking_execution_lines el ON el.execution_id = e.id
            JOIN items i ON i.id = el.item_id
            LEFT JOIN employees emp ON emp.id = el.employee_id
            WHERE b.customer_id = @customerId
              AND (cardinality(@branchIds::uuid[]) = 0
                   OR e.branch_id = ANY(@branchIds::uuid[]))
            ORDER BY e.execution_date DESC, e.created_at DESC, el.id DESC
            LIMIT @limit
            """, new { customerId, branchIds = branchIds.ToArray(),
                limit = Math.Clamp(limit, 1, 500) },
            cancellationToken: ct))).ToList();
    }
}
