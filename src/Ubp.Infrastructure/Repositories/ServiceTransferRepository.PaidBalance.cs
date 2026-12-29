using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// الرصيد المدفوع غير المستهلك القابل للنقل من حجز مصدر — 0315.
/// = العربون + مدفوعات الحجز + تحويلات مدفوعة واردة − تحويلات مدفوعة صادرة
///   − قيمة المنفذ فعلياً − قيمة التسوية/المسترد،
/// وبسقف قيمة الاستحقاق المتبقي حتى لا يُنقل رصيد استُهلك أو استُرد.
/// الجزء النقدي يُحسب بالتوازي حتى لا تتحول تحميلات غير نقدية إلى استرداد نقدي.
/// </summary>
public sealed partial class ServiceTransferRepository
{
    internal sealed record PaidBalance(decimal Total, decimal Cash);

    internal static async Task<PaidBalance> AvailablePaidAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid bookingId, CancellationToken ct = default)
    {
        var row = await connection.QuerySingleOrDefaultAsync<(decimal Total, decimal Cash)>(
            new CommandDefinition("""
            WITH b AS (SELECT * FROM bookings WHERE id = @bookingId),
            paid AS (
                SELECT b.deposit_amount
                       + COALESCE((SELECT SUM(amount) FROM booking_payments
                                   WHERE booking_id = b.id), 0)
                       + COALESCE((SELECT SUM(paid_amount)
                                   FROM service_transfer_paid_allocations
                                   WHERE target_booking_id = b.id AND status = 'active'), 0)
                       - COALESCE((SELECT SUM(paid_amount)
                                   FROM service_transfer_paid_allocations
                                   WHERE source_booking_id = b.id AND status = 'active'), 0)
                           AS total_paid,
                       b.deposit_amount
                       + COALESCE((SELECT SUM(amount) FROM booking_payments
                                   WHERE booking_id = b.id AND voucher_id IS NOT NULL), 0)
                       + COALESCE((SELECT SUM(cash_paid_amount)
                                   FROM service_transfer_paid_allocations
                                   WHERE target_booking_id = b.id AND status = 'active'), 0)
                       - COALESCE((SELECT SUM(cash_paid_amount)
                                   FROM service_transfer_paid_allocations
                                   WHERE source_booking_id = b.id AND status = 'active'), 0)
                           AS cash_paid,
                       b.total_amount, b.settled_amount,
                       COALESCE((SELECT SUM(transfer_value)
                                 FROM service_transfer_paid_allocations
                                 WHERE source_booking_id = b.id AND status = 'active'), 0)
                           AS transfer_out_value,
                       COALESCE((SELECT SUM(ROUND(
                                     LEAST(GREATEST(l.delivered_qty, l.invoiced_qty),
                                           l.quantity)
                                     / NULLIF(l.quantity, 0) * l.total_amount, 2))
                                 FROM booking_lines l WHERE l.booking_id = b.id), 0)
                           AS executed_value,
                       COALESCE((SELECT SUM(GREATEST(refund_amount, 0))
                                 FROM customer_account_settlement_lines
                                 WHERE booking_id = b.id), 0) AS refunded,
                       COALESCE((SELECT SUM(refund_amount + revenue_adjustment)
                                 FROM customer_account_settlement_lines
                                 WHERE booking_id = b.id), 0)
                           AS settlement_adjustment
                FROM b
            )
            -- يخرج من الرصيد المدفوع الأكبر من المسترد الفعلي وقيمة المسوّى
            -- الصافية من أثر التسوية؛ قيمة المسوّى جزئيًا كلها لا تخرج
            -- وإلا نقص رصيد الباقي — 0373.
            SELECT GREATEST(LEAST(
                       total_paid - executed_value
                           - GREATEST(refunded,
                                      settled_amount - settlement_adjustment),
                       total_amount - executed_value - settled_amount
                           + settlement_adjustment
                           - transfer_out_value), 0) AS Total,
                   GREATEST(LEAST(
                       cash_paid - executed_value
                           - GREATEST(refunded,
                                      settled_amount - settlement_adjustment),
                       total_amount - executed_value - settled_amount
                           + settlement_adjustment
                           - transfer_out_value), 0) AS Cash
            FROM paid
            """, new { bookingId }, tx, cancellationToken: ct));
        return new PaidBalance(Math.Round(row.Total, 2, MidpointRounding.AwayFromZero),
            Math.Round(Math.Min(row.Cash, row.Total), 2, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// هل استُخدم حجز المستلمة بما يمنع تعديل/حذف/عكس التحويل أو إصلاحه تلقائياً؟
    /// التنفيذ وحده لا يمنع الإصلاح (الرصيد المنقول يغطيه)، لكنه يمنع التعديل والعكس.
    /// </summary>
    internal static async Task<string?> TargetUsageBlockAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid targetBookingId, bool allowExecuted,
        CancellationToken ct = default)
    {
        var row = await connection.QuerySingleAsync<(bool Paid, bool Charged, bool Settled,
            bool Onward, bool Executed)>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM booking_payments WHERE booking_id = @id
                           AND booking_charge_id IS NULL)
                       OR COALESCE((SELECT deposit_amount FROM bookings WHERE id = @id), 0) > 0
                       AS Paid,
                   EXISTS (SELECT 1 FROM booking_charges WHERE booking_id = @id
                           AND status <> 'cancelled') AS Charged,
                   EXISTS (SELECT 1 FROM customer_account_settlement_lines
                           WHERE booking_id = @id)
                       OR COALESCE((SELECT settled_amount FROM bookings WHERE id = @id), 0) > 0
                       OR EXISTS (SELECT 1 FROM booking_lines
                                  WHERE booking_id = @id AND settled_qty > 0) AS Settled,
                   EXISTS (SELECT 1 FROM service_transfer_paid_allocations
                           WHERE source_booking_id = @id AND status = 'active')
                       OR EXISTS (SELECT 1 FROM service_transfer_lines tl
                                  JOIN booking_lines bl ON bl.id = tl.from_booking_line_id
                                  JOIN service_transfers t ON t.id = tl.transfer_id
                                  WHERE bl.booking_id = @id
                                    AND t.status IN ('draft', 'posted')) AS Onward,
                   EXISTS (SELECT 1 FROM booking_lines WHERE booking_id = @id
                           AND (delivered_qty > 0 OR invoiced_qty > 0)) AS Executed
            """, new { id = targetBookingId }, tx, cancellationToken: ct));
        if (row.Paid) return "recipient_paid";
        if (row.Charged) return "recipient_charged";
        if (row.Settled) return "recipient_settled";
        if (row.Onward) return "recipient_transferred_onward";
        if (row.Executed && !allowExecuted) return "recipient_executed";
        return null;
    }

    internal static async Task EnsureTargetUnusedAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid targetBookingId, CancellationToken ct = default)
    {
        if (await TargetUsageBlockAsync(connection, tx, targetBookingId, false, ct) is not null)
            throw new ValidationAppException("validation.transfer_edit_locked");
    }

    /// <summary>قيمة سطر مصدر بنسبة الكمية المحوَّلة، حافظةً الخصم والضريبة.</summary>
    internal static (decimal Value, decimal Net, decimal Tax) ProportionalValue(
        decimal quantity, decimal sourceQuantity, decimal sourceTotal,
        decimal sourceNet, decimal sourceTax)
    {
        if (sourceQuantity <= 0 || sourceTotal <= 0) return (0, 0, 0);
        var ratio = Math.Min(quantity / sourceQuantity, 1m);
        var value = Math.Round(sourceTotal * ratio, 2, MidpointRounding.AwayFromZero);
        var tax = Math.Round(sourceTax * ratio, 2, MidpointRounding.AwayFromZero);
        if (tax > value) tax = value;
        return (value, value - tax, tax);
    }
}
