using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class ReservationRepository
{
    /// <summary>
    /// رصيد عميل من الخدمات في فرع الشفت، من نفس عروض شاشة الخدمات المحجوزة:
    /// الكمية المتبقية من <c>v_customer_reservations</c>، والمدفوع نصيب السطر وغير المحصل
    /// («عليه») من <c>v_customer_line_paid</c>، والمدفوع الصافي للحجز من
    /// <c>v_customer_booking_balances</c> (شاملاً التحويلات المدفوعة وارداً وصادراً
    /// والتحميلات على موظف/حساب ضمن مدفوعات الحجز).
    /// «ليه» لكل سطر = الجزء المدفوع الذي يغطي كمية متبقية لم تُنفذ بعد
    /// (المدفوع ناقص قيمة المنفذ/المسوّى، بحد قيمة المتبقي) + نصيب السطر من أي زيادة
    /// مدفوعة فوق القيمة المحتفظ بها بعد التحويلات الصادرة والتسوية. وتُرجع الزيادة
    /// المدفوعة وحدها منفصلة لأن عمود «مبالغ غير مسددة» الموقّع في الحوار
    /// = غير المحصل ناقص الزيادة فقط؛ فالمسدد مع كمية متبقية يظهر صفراً لا سالباً
    /// بقيمة الكمية المتبقية المدفوعة.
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

        var rows = await connection.QueryAsync<CustomerServiceBalanceRow>(
            new CommandDefinition("""
                WITH transfer_out AS (
                    SELECT source_booking_line_id, SUM(transfer_value) AS value
                    FROM service_transfer_paid_allocations
                    WHERE status = 'active'
                    GROUP BY source_booking_line_id
                ), lines AS (
                    SELECT r.booking_id, r.item_id, r.item_code, r.item_name,
                           r.remaining_qty, r.remaining_value,
                           COALESCE(u.paid_amount, 0) AS paid_amount,
                           COALESCE(u.uncollected_value, 0) AS uncollected_value,
                           (GREATEST(l.delivered_qty, l.invoiced_qty) + l.settled_qty)
                               * r.unit_price AS executed_value,
                           GREATEST(r.booked_qty * r.unit_price
                                    - COALESCE(t.value, 0), 0) AS retained_value,
                           bb.paid_amount AS booking_paid,
                           bb.settled_amount AS booking_settled
                    FROM v_customer_reservations r
                    LEFT JOIN v_customer_line_paid u
                           ON u.booking_line_id = r.booking_line_id
                    JOIN booking_lines l ON l.id = r.booking_line_id
                    JOIN v_customer_booking_balances bb ON bb.booking_id = r.booking_id
                    LEFT JOIN transfer_out t
                           ON t.source_booking_line_id = r.booking_line_id
                    WHERE r.branch_id = @branchId AND r.customer_id = @customerId
                ), booking_excess AS (
                    SELECT booking_id,
                           GREATEST(MAX(booking_paid) - SUM(retained_value)
                                    - MAX(booking_settled), 0) AS excess,
                           SUM(retained_value) AS retained_total,
                           COUNT(*) AS line_count
                    FROM lines
                    GROUP BY booking_id
                ), calc AS (
                    SELECT l.item_id, l.item_code, l.item_name, l.remaining_qty,
                           l.uncollected_value,
                           LEAST(l.remaining_value,
                                 GREATEST(l.paid_amount - l.executed_value, 0))
                           + CASE WHEN e.retained_total > 0
                                  THEN ROUND(e.excess * l.retained_value
                                             / e.retained_total, 2)
                                  ELSE ROUND(e.excess / e.line_count, 2)
                             END AS due_to_customer,
                           CASE WHEN e.retained_total > 0
                                THEN ROUND(e.excess * l.retained_value
                                           / e.retained_total, 2)
                                ELSE ROUND(e.excess / e.line_count, 2)
                           END AS overpaid_amount
                    FROM lines l
                    JOIN booking_excess e ON e.booking_id = l.booking_id
                )
                SELECT item_id AS ItemId, item_code AS ItemCode, item_name AS ItemName,
                       SUM(remaining_qty) AS RemainingQty,
                       ROUND(SUM(due_to_customer), 2) AS DueToCustomer,
                       ROUND(SUM(uncollected_value), 2) AS DueFromCustomer,
                       ROUND(SUM(overpaid_amount), 2) AS OverpaidAmount
                FROM calc
                -- نفس «خدمات ما زالت مفتوحة» في الشاشة، مضافاً إليها الزيادة المدفوعة
                -- وحدها (كمية صفر وغير محصل صفر لكن للعميل مبلغ).
                WHERE remaining_qty <> 0 OR uncollected_value <> 0
                   OR due_to_customer <> 0
                GROUP BY item_id, item_code, item_name
                ORDER BY item_name, item_code
                """, new { branchId, customerId }, cancellationToken: ct));
        head.Rows = rows.ToList();
        return head;
    }
}
