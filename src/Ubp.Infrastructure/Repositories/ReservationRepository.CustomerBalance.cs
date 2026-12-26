using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class ReservationRepository
{
    /// <summary>
    /// رصيد عميل من الخدمات في فرع الشفت، بالحساب المشترك نفسه الذي تُحفظ به
    /// لقطة إغلاق الشفت (<see cref="CustomerBalanceSql"/>) — فلا يختلف العرض
    /// الحي عن اللقطة لحظة الإغلاق.
    /// </summary>
    public async Task<CustomerServiceBalance?> GetCustomerServiceBalanceAsync(
        Guid branchId, Guid customerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var head = await connection.QuerySingleOrDefaultAsync<CustomerServiceBalance>(
            new CommandDefinition("""
                SELECT c.id AS CustomerId, c.name_ar AS CustomerName,
                       b.id AS BranchId, b.name_ar AS BranchName
                FROM customers c
                CROSS JOIN branches b
                WHERE c.id = @customerId AND b.id = @branchId
                """, new { branchId, customerId }, cancellationToken: ct));
        if (head is null) return null;

        var lines = await connection.QueryAsync<CustomerServiceBalanceLine>(
            new CommandDefinition(CustomerBalanceSql.LinesSelect,
                new { branchId, customerIds = new[] { customerId } },
                cancellationToken: ct));
        head.Rows = CustomerBalanceSql.Aggregate(lines);
        head.UnallocatedAdvanceAmount = await UnallocatedAdvanceLedger.BalanceAsync(
            connection, branchId, customerId, ct);
        return head;
    }
}
