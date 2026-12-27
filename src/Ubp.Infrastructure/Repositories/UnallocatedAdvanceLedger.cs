using Dapper;
using Ubp.Core.Results;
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
    internal const string SettlementConversion = "settlement_conversion";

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

    /// <summary>
    /// تحويل قيمة تسوية بلصات/كميات إلى رصيد غير مخصص — 0365: حركة
    /// إيداع مصدرها التسوية نفسها بلا سند قبض، فلا حركة خزينة ولا
    /// تحصيل وهمي، والرصيد لفرع الحجز وحده ويُستخدم كأي إيداع.
    /// </summary>
    internal static Task InsertSettlementDepositAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid customerId, Guid settlementId,
        decimal amount, Guid userId, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_unallocated_advance_movements
                (id, branch_id, customer_id, settlement_id, movement_type,
                 source_kind, amount, status, notes, created_by)
            VALUES (@id, @branchId, @customerId, @settlementId, 'deposit',
                    @sourceKind, @amount, 'active',
                    'تحويل تسوية إلى دفعة مقدمة غير مخصصة', @userId)
            """, new { id = Guid.CreateVersion7(), branchId, customerId,
                settlementId, sourceKind = SettlementConversion, amount, userId },
            tx, cancellationToken: ct));

    /// <summary>هدف تخصيص الاستخدام: حجز أو فاتورة خدمة منفذة بمبلغه.</summary>
    internal sealed record AllocationTarget(Guid Id, bool IsInvoice, decimal Amount);

    private sealed class DepositRow
    {
        public Guid Id { get; set; }
        public Guid? VoucherId { get; set; }
        public decimal Remaining { get; set; }
    }

    /// <summary>
    /// استخدام الرصيد كطريقة سداد — 0360: يقفل حركات الإيداع للعميل
    /// والفرع وحدهما، ويوزع الاستخدام بالأقدم أولاً على الأهداف،
    /// ويسجل حركة تخصيص سالبة لكل جزء مع تخصيصه على الحجز/الفاتورة
    /// بسند الإيداع نفسه، فلا حركة خزينة جديدة ولا استخدام مزدوج.
    /// </summary>
    internal static async Task AllocateAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid customerId, decimal amount,
        IReadOnlyList<AllocationTarget> targets, Guid userId, CancellationToken ct)
    {
        amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        if (amount < 0)
            throw new ValidationAppException("validation.unallocated_advance_amount");
        if (amount == 0) return;
        if (Math.Round(targets.Sum(t => t.Amount), 2, MidpointRounding.AwayFromZero)
            < amount)
            throw new ValidationAppException("validation.unallocated_advance_amount");

        var deposits = (await connection.QueryAsync<DepositRow>(new CommandDefinition("""
            SELECT m.id AS Id, m.voucher_id AS VoucherId,
                   m.amount + COALESCE((SELECT SUM(a.amount)
                       FROM customer_unallocated_advance_movements a
                       WHERE a.source_movement_id = m.id AND a.status = 'active'), 0)
                       AS Remaining
            FROM customer_unallocated_advance_movements m
            LEFT JOIN vouchers v ON v.id = m.voucher_id
            WHERE m.branch_id = @branchId AND m.customer_id = @customerId
              AND m.status = 'active' AND m.movement_type = 'deposit'
              AND (v.id IS NULL OR (v.status IN ('draft', 'posted')
                   AND NOT v.is_reversed))
            ORDER BY m.created_at, m.id
            FOR UPDATE OF m
            """, new { branchId, customerId }, tx, cancellationToken: ct))).ToList();
        if (deposits.Sum(d => Math.Max(d.Remaining, 0)) < amount)
            throw new ValidationAppException(
                "validation.unallocated_advance_insufficient");

        var remaining = amount;
        foreach (var target in targets)
        {
            var targetRemaining = Math.Round(target.Amount, 2,
                MidpointRounding.AwayFromZero);
            foreach (var deposit in deposits)
            {
                if (remaining <= 0 || targetRemaining <= 0) break;
                var take = Math.Min(Math.Min(deposit.Remaining, targetRemaining),
                    remaining);
                if (take <= 0) continue;
                deposit.Remaining -= take;
                targetRemaining -= take;
                remaining -= take;

                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO customer_unallocated_advance_movements
                        (id, branch_id, customer_id, voucher_id, booking_id,
                         target_document_id, source_movement_id, movement_type,
                         source_kind, amount, status, notes, created_by)
                    VALUES (@id, @branchId, @customerId, @voucherId,
                            @bookingId, @documentId, @sourceId, 'allocation',
                            'allocation', @amount, 'active',
                            'دفعة مقدمة غير مخصصة', @userId)
                    """, new { id = Guid.CreateVersion7(), branchId, customerId,
                        voucherId = deposit.VoucherId,
                        bookingId = target.IsInvoice ? (Guid?)null : target.Id,
                        documentId = target.IsInvoice ? target.Id : (Guid?)null,
                        sourceId = deposit.Id, amount = -take, userId },
                    tx, cancellationToken: ct));

                if (target.IsInvoice)
                {
                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO document_allocations
                            (source_voucher_id, target_document_id, amount)
                        VALUES (@voucherId, @documentId, @amount)
                        ON CONFLICT (source_voucher_id, target_document_id)
                        DO UPDATE SET amount = document_allocations.amount
                                               + EXCLUDED.amount
                        """, new { voucherId = deposit.VoucherId,
                            documentId = target.Id, amount = take },
                        tx, cancellationToken: ct));
                    await connection.ExecuteAsync(new CommandDefinition("""
                        UPDATE commercial_documents
                        SET allocated_total = allocated_total + @take
                        WHERE id = @documentId
                        """, new { take, documentId = target.Id }, tx,
                        cancellationToken: ct));
                }
                else
                {
                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO booking_payments
                            (booking_id, voucher_id, amount, created_by, notes,
                             allocation_kind)
                        VALUES (@bookingId, @voucherId, @amount, @userId,
                                'دفعة مقدمة غير مخصصة', 'unallocated_advance')
                        ON CONFLICT (voucher_id, booking_id)
                        DO UPDATE SET amount = booking_payments.amount
                                               + EXCLUDED.amount
                        """, new { bookingId = target.Id,
                            voucherId = deposit.VoucherId, amount = take, userId },
                        tx, cancellationToken: ct));
                }
            }
            if (remaining <= 0) break;
        }
        if (remaining != 0)
            throw new ValidationAppException(
                "validation.unallocated_advance_insufficient");
    }

    /// <summary>
    /// استرداد نقدي من الرصيد — 0361: حركة سالبة لكل جزء مرتبطة بحركة
    /// الإيداع الأقدم أولاً وبسند الصرف، فينقص رصيد الفرع وحده ولا
    /// يُسترد المبلغ مرتين. حذف/إلغاء سند الصرف المسودة يعكس حركاته
    /// فيعود الرصيد كما كان.
    /// </summary>
    internal static async Task RefundAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid customerId, Guid refundVoucherId,
        decimal amount, Guid userId, CancellationToken ct)
    {
        amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0)
            throw new ValidationAppException("validation.unallocated_advance_amount");
        var deposits = (await connection.QueryAsync<DepositRow>(new CommandDefinition("""
            SELECT m.id AS Id, m.voucher_id AS VoucherId,
                   m.amount + COALESCE((SELECT SUM(a.amount)
                       FROM customer_unallocated_advance_movements a
                       WHERE a.source_movement_id = m.id AND a.status = 'active'), 0)
                       AS Remaining
            FROM customer_unallocated_advance_movements m
            LEFT JOIN vouchers v ON v.id = m.voucher_id
            WHERE m.branch_id = @branchId AND m.customer_id = @customerId
              AND m.status = 'active' AND m.movement_type = 'deposit'
              AND (v.id IS NULL OR (v.status IN ('draft', 'posted')
                   AND NOT v.is_reversed))
            ORDER BY m.created_at, m.id
            FOR UPDATE OF m
            """, new { branchId, customerId }, tx, cancellationToken: ct))).ToList();
        if (deposits.Sum(d => Math.Max(d.Remaining, 0)) < amount)
            throw new ValidationAppException(
                "validation.unallocated_advance_insufficient");
        var remaining = amount;
        foreach (var deposit in deposits)
        {
            if (remaining <= 0) break;
            var take = Math.Min(Math.Max(deposit.Remaining, 0), remaining);
            if (take <= 0) continue;
            remaining -= take;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO customer_unallocated_advance_movements
                    (id, branch_id, customer_id, voucher_id, source_movement_id,
                     movement_type, source_kind, amount, status, notes, created_by)
                VALUES (@id, @branchId, @customerId, @refundVoucherId, @sourceId,
                        'refund', 'refund', @amount, 'active',
                        'استرداد دفعة مقدمة غير مخصصة', @userId)
                """, new { id = Guid.CreateVersion7(), branchId, customerId,
                    refundVoucherId, sourceId = deposit.Id, amount = -take, userId },
                tx, cancellationToken: ct));
        }
        if (remaining != 0)
            throw new ValidationAppException(
                "validation.unallocated_advance_insufficient");
    }

    internal static Task<decimal> BalanceAsync(NpgsqlConnection connection,
        Guid branchId, Guid customerId, CancellationToken ct,
        NpgsqlTransaction? tx = null) =>
        connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(m.amount), 0)
            FROM customer_unallocated_advance_movements m
            LEFT JOIN vouchers v ON v.id = m.voucher_id
            WHERE m.branch_id = @branchId AND m.customer_id = @customerId
              AND m.status = 'active'
              AND (v.id IS NULL OR (v.status IN ('draft', 'posted')
                   AND NOT v.is_reversed))
            """, new { branchId, customerId }, tx, cancellationToken: ct));
}
