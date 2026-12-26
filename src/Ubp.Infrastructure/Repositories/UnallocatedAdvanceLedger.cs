using Dapper;
using Npgsql;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// دفتر حركات «دفعة مقدمة غير مخصصة» لكل عميل وفرع لوحده — 0358.
/// الحركة توسّم الجزء غير المخصص من سند القبض صراحةً، فلا يختلط
/// بسندات القبض العامة ولا يدخل تخصيصات الفواتير أو تسوية الدكتور
/// الخارجي، والرصيد مجموع الحركات النشطة على سندات مسودة/مرحّلة
/// غير معكوسة لنفس العميل والفرع فقط.
/// </summary>
internal static class UnallocatedAdvanceLedger
{
    internal const string Standalone = "standalone";
    internal const string CheckoutExcess = "checkout_excess";
    internal const string CollectionExcess = "collection_excess";

    internal static Task InsertDepositAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid customerId, Guid voucherId,
        decimal amount, string sourceKind, Guid userId, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_unallocated_advance_movements
                (id, branch_id, customer_id, voucher_id, movement_type, source_kind,
                 amount, status, created_by)
            VALUES (@id, @branchId, @customerId, @voucherId, 'deposit', @sourceKind,
                    @amount, 'active', @userId)
            """, new { id = Guid.CreateVersion7(), branchId, customerId, voucherId,
                sourceKind, amount, userId }, tx, cancellationToken: ct));

    internal static Task<decimal> BalanceAsync(NpgsqlConnection connection,
        Guid branchId, Guid customerId, CancellationToken ct,
        NpgsqlTransaction? tx = null) =>
        connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(m.amount), 0)
            FROM customer_unallocated_advance_movements m
            JOIN vouchers v ON v.id = m.voucher_id
            WHERE m.branch_id = @branchId AND m.customer_id = @customerId
              AND m.status = 'active'
              AND v.status IN ('draft', 'posted') AND NOT v.is_reversed
            """, new { branchId, customerId }, tx, cancellationToken: ct));
}
