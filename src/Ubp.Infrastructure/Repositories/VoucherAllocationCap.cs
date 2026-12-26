using Dapper;
using Npgsql;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// سقف تخصيص إيصال التحصيل عند صافي السند (الإجمالي − عمولة العميلة):
/// مجموع تخصيصات الحجوزات (<c>booking_payments</c>) والفواتير
/// (<c>document_allocations</c>) معاً لا يتجاوز الصافي أبداً. عند تعديل
/// الإيصال تتحرك التخصيصات بنفس نسبة تغيّر الصافي كما كانت، لكن بسقف
/// الصافي الجديد — فحالة قديمة تخصيصها أكبر من صافيها (١٬٩٩٣٫٤٩ على
/// صافي ١٬١٨٨٫١٢) تنزل للصافي ولا تبقى فوقه بنسبة التغيّر. التوزيع
/// تناسبي بين السطور، وسطر الفاتورة لا يتجاوز إجمالي فاتورته ناقص
/// تخصيصات السندات الأخرى، و<code>allocated_total</code> للفاتورة
/// يُعاد ضبطه على مجموع تخصيصاتها الفعلي. السطر الذي يصل صفراً يُحذف
/// (قيد المبلغ أكبر من صفر) بدل كتابة صفر مرفوض.
/// </summary>
internal static class VoucherAllocationCap
{
    private sealed class AllocationRow
    {
        public string Kind { get; set; } = "";
        public Guid Id { get; set; }
        public Guid TargetId { get; set; }
        public decimal Amount { get; set; }
        public decimal? Cap { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    /// <summary>
    /// إعادة قياس التخصيصات بنسبة تغيّر الصافي مع سقف الصافي الجديد.
    /// يعيد (قبل، بعد). بلا تغيير إن كان المجموع أصلاً عند الهدف.
    /// </summary>
    internal static async Task<(decimal Before, decimal After)> RescaleAndCapAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid voucherId,
        decimal oldNet, decimal newNet, CancellationToken ct)
    {
        // سند استُخدم جزء من دفعته غير المخصصة: تعديله/إعادة قياسه يكسر
        // ربط التخصيص بمصدره، فيُرفض حتى يُعكس الاستخدام أولاً — 0360.
        var used = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM customer_unallocated_advance_movements
                           WHERE voucher_id = @voucherId AND status = 'active'
                             AND movement_type = 'allocation')
               OR EXISTS (SELECT 1 FROM customer_unallocated_advance_movements r
                          JOIN customer_unallocated_advance_movements d
                            ON d.id = r.source_movement_id
                          WHERE d.voucher_id = @voucherId AND r.status = 'active'
                            AND r.movement_type = 'refund')
            """, new { voucherId }, tx, cancellationToken: ct));
        if (used)
            throw new ValidationAppException(
                "validation.unallocated_advance_used_edit");
        var rows = await LoadAsync(connection, tx, voucherId, ct);
        var before = rows.Sum(r => r.Amount);
        if (rows.Count == 0) return (0, 0);

        var proportional = oldNet > 0
            ? Math.Round(before * newNet / oldNet, 2, MidpointRounding.AwayFromZero)
            : before;
        var target = Math.Min(proportional, Math.Max(newNet, 0m));
        target = Math.Round(target, 2, MidpointRounding.AwayFromZero);
        if (target == before && before <= newNet) return (before, before);

        var amounts = Distribute(rows, target);
        var after = 0m;
        for (var i = 0; i < rows.Count; i++)
        {
            after += amounts[i];
            if (amounts[i] == rows[i].Amount) continue;
            if (rows[i].Kind == "booking")
            {
                if (amounts[i] <= 0)
                    await connection.ExecuteAsync(new CommandDefinition(
                        "DELETE FROM booking_payments WHERE id = @id",
                        new { id = rows[i].Id }, tx, cancellationToken: ct));
                else
                    await connection.ExecuteAsync(new CommandDefinition(
                        "UPDATE booking_payments SET amount = @amount WHERE id = @id",
                        new { amount = amounts[i], id = rows[i].Id }, tx,
                        cancellationToken: ct));
            }
            else if (rows[i].Kind == "unallocated_advance")
            {
                if (amounts[i] <= 0)
                    await connection.ExecuteAsync(new CommandDefinition("""
                        UPDATE customer_unallocated_advance_movements
                        SET status = 'reversed', reversed_at = now() WHERE id = @id
                        """, new { id = rows[i].Id }, tx, cancellationToken: ct));
                else
                    await connection.ExecuteAsync(new CommandDefinition("""
                        UPDATE customer_unallocated_advance_movements
                        SET amount = @amount WHERE id = @id
                        """, new { amount = amounts[i], id = rows[i].Id }, tx,
                        cancellationToken: ct));
            }
            else
            {
                if (amounts[i] <= 0)
                    await connection.ExecuteAsync(new CommandDefinition(
                        "DELETE FROM document_allocations WHERE id = @id",
                        new { id = rows[i].Id }, tx, cancellationToken: ct));
                else
                    await connection.ExecuteAsync(new CommandDefinition(
                        "UPDATE document_allocations SET amount = @amount WHERE id = @id",
                        new { amount = amounts[i], id = rows[i].Id }, tx,
                        cancellationToken: ct));
                // allocated_total للفاتورة = مجموع تخصيصاتها الفعلي بعد
                // التعديل، بسقف إجمالي الفاتورة (قيد قاعدة البيانات).
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE commercial_documents
                    SET allocated_total = LEAST(total, COALESCE((
                        SELECT SUM(amount) FROM document_allocations
                        WHERE target_document_id = @targetId), 0))
                    WHERE id = @targetId
                    """, new { targetId = rows[i].TargetId }, tx,
                    cancellationToken: ct));
            }
        }
        return (before, after);
    }

    /// <summary>سقف فقط بلا إعادة قياس نسبة: المجموع ينزل للصافي إن تجاوزه.</summary>
    internal static Task<(decimal Before, decimal After)> CapOnlyAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid voucherId,
        decimal net, CancellationToken ct) =>
        RescaleAndCapAsync(connection, tx, voucherId, net, net, ct);

    private static async Task<List<AllocationRow>> LoadAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid voucherId,
        CancellationToken ct)
    {
        var rows = new List<AllocationRow>();
        rows.AddRange(await connection.QueryAsync<AllocationRow>(new CommandDefinition("""
            SELECT 'booking' AS Kind, id AS Id, booking_id AS TargetId,
                   amount AS Amount, NULL::numeric AS Cap, paid_at AS CreatedAt
            FROM booking_payments WHERE voucher_id = @voucherId FOR UPDATE
            """, new { voucherId }, tx, cancellationToken: ct)));
        rows.AddRange(await connection.QueryAsync<AllocationRow>(new CommandDefinition("""
            SELECT 'invoice' AS Kind, a.id AS Id, a.target_document_id AS TargetId,
                   a.amount AS Amount,
                   GREATEST(d.total - COALESCE((
                       SELECT SUM(o.amount) FROM document_allocations o
                       WHERE o.target_document_id = a.target_document_id
                         AND o.source_voucher_id <> @voucherId), 0), 0) AS Cap,
                   a.created_at AS CreatedAt
            FROM document_allocations a
            JOIN commercial_documents d ON d.id = a.target_document_id
            WHERE a.source_voucher_id = @voucherId FOR UPDATE OF a
            """, new { voucherId }, tx, cancellationToken: ct)));
        rows.AddRange(await connection.QueryAsync<AllocationRow>(new CommandDefinition("""
            SELECT 'unallocated_advance' AS Kind, id AS Id, voucher_id AS TargetId,
                   amount AS Amount, NULL::numeric AS Cap, created_at AS CreatedAt
            FROM customer_unallocated_advance_movements
            WHERE voucher_id = @voucherId AND status = 'active'
              AND movement_type = 'deposit' FOR UPDATE
            """, new { voucherId }, tx, cancellationToken: ct)));
        return rows.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToList();
    }

    /// <summary>
    /// توزيع الهدف تناسبياً على السطور مع سقف كل سطر فاتورة، والباقي من
    /// التقريب/السقف ينتقل للسطور التالية حتى يقفل المجموع على الهدف
    /// أو تنفد السقوف.
    /// </summary>
    private static decimal[] Distribute(List<AllocationRow> rows, decimal target)
    {
        var amounts = new decimal[rows.Count];
        var before = rows.Sum(r => r.Amount);
        if (target <= 0 || before <= 0) return amounts;
        var remaining = target;
        for (var i = 0; i < rows.Count; i++)
        {
            var isLast = i == rows.Count - 1;
            var amount = isLast
                ? remaining
                : Math.Round(target * rows[i].Amount / before, 2,
                    MidpointRounding.AwayFromZero);
            amount = Math.Clamp(amount, 0, remaining);
            if (rows[i].Cap is { } cap) amount = Math.Min(amount, cap);
            amounts[i] = amount;
            remaining -= amount;
        }
        // باقٍ بسبب سقف فاتورة: يُوزَّع على سطور لم تبلغ سقفها.
        for (var i = 0; i < rows.Count && remaining > 0; i++)
        {
            var room = rows[i].Cap is { } cap ? cap - amounts[i] : remaining;
            var add = Math.Min(room, remaining);
            if (add <= 0) continue;
            amounts[i] += add;
            remaining -= add;
        }
        return amounts;
    }

    /// <summary>
    /// سند شفت مقفول معتمد نهائياً لا يُعدَّل ولا يُصلَح ولا تُمسّ
    /// لقطته: مربوطاً بالشفت المعتمد، أو بلا ربط وأُنشئ داخل نافذته.
    /// </summary>
    internal static async Task EnsureNotInApprovedShiftAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid voucherId,
        CancellationToken ct)
    {
        var approved = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1 FROM vouchers v
                JOIN cashier_shifts s
                  ON (s.id = v.shift_id
                      OR (v.shift_id IS NULL AND s.branch_id = v.branch_id
                          AND v.created_at >= s.opened_at
                          AND s.closed_at IS NOT NULL
                          AND v.created_at <= s.closed_at))
                WHERE v.id = @voucherId AND s.status = 'closed'
                  AND s.review_status = 'reviewed')
            """, new { voucherId }, tx, cancellationToken: ct));
        if (approved)
            throw new ValidationAppException("validation.shift_edit_locked");
    }

    /// <summary>
    /// حذف كل تخصيصات سند (حجوزات وفواتير) مع إعادة ضبط
    /// <c>allocated_total</code> للفواتير المتأثرة على مجموع تخصيصاتها
    /// الباقية — لحذف إيصال POS مسودة أو عكس مرحّله.
    /// </summary>
    internal static async Task DeleteAllAllocationsAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid voucherId,
        CancellationToken ct)
    {
        // إيداع استُرد جزء منه نقداً لا يُحذف/يُعكس، وإلا استُرد مرتين — 0361.
        var refunded = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM customer_unallocated_advance_movements r
                           JOIN customer_unallocated_advance_movements d
                             ON d.id = r.source_movement_id
                           WHERE d.voucher_id = @voucherId AND r.status = 'active'
                             AND r.movement_type = 'refund')
            """, new { voucherId }, tx, cancellationToken: ct));
        if (refunded)
            throw new ValidationAppException(
                "validation.unallocated_advance_used_edit");
        var invoiceIds = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT DISTINCT target_document_id FROM document_allocations
            WHERE source_voucher_id = @voucherId
            """, new { voucherId }, tx, cancellationToken: ct))).ToArray();
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM booking_payments WHERE voucher_id = @voucherId",
            new { voucherId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_unallocated_advance_movements
            SET status = 'reversed', reversed_at = now()
            WHERE voucher_id = @voucherId AND status = 'active'
            """, new { voucherId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM document_allocations WHERE source_voucher_id = @voucherId",
            new { voucherId }, tx, cancellationToken: ct));
        foreach (var invoiceId in invoiceIds)
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE commercial_documents
                SET allocated_total = LEAST(total, COALESCE((
                    SELECT SUM(amount) FROM document_allocations
                    WHERE target_document_id = @invoiceId), 0))
                WHERE id = @invoiceId
                """, new { invoiceId }, tx, cancellationToken: ct));
    }
}
