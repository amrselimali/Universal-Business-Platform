using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// حساب رصيد العميل من الخدمات سطراً سطراً — مصدر واحد مشترك بين العرض الحي
/// (زر الرصيد في شفت مفتوح) وحفظ لقطة إغلاق الشفت، حتى لا تختلف اللقطة عن
/// الحي لحظة الإغلاق أبداً. نفس عروض شاشة الخدمات المحجوزة:
/// <c>v_customer_reservations</c> للكميات، <c>v_customer_line_paid</c>
/// للمدفوع نصيب السطر وغير المحصل، <c>v_customer_booking_balances</c>
/// للمدفوع الصافي للحجز شاملاً التحويلات المدفوعة والتحميلات.
/// المعلمات: <c>@branchId</c> و<c>@customerIds</c> (uuid[]).
/// «ليه» لكل سطر = المدفوع الذي يغطي كمية متبقية لم تُنفذ بعد + نصيب السطر
/// من زيادة مدفوعة فوق القيمة المحتفظ بها؛ والزيادة وحدها منفصلة لأن
/// «مبالغ غير مسددة» الموقعة = غير المحصل ناقص الزيادة فقط.
/// </summary>
internal static class CustomerBalanceSql
{
    public const string CalcCte = """
        WITH transfer_out AS (
            SELECT source_booking_line_id, SUM(transfer_value) AS value
            FROM service_transfer_paid_allocations
            WHERE status = 'active'
            GROUP BY source_booking_line_id
        ), lines AS (
            SELECT r.customer_id, r.booking_id, r.booking_no, r.booking_date,
                   r.booking_line_id, r.item_id, r.item_code, r.item_name,
                   r.unit_price, r.remaining_qty, r.remaining_value,
                   COALESCE(u.paid_amount, 0) AS paid_amount,
                   COALESCE(u.uncollected_value, 0) AS uncollected_value,
                   GREATEST(l.delivered_qty, l.invoiced_qty) * r.unit_price
                       + COALESCE(u.settlement_adjustment_amount, 0)
                       AS executed_value,
                   GREATEST(r.booked_qty * r.unit_price
                            - COALESCE(t.value, 0), 0) AS retained_value,
                   -- قيمة السطر العلاجي محمَّلة على الموظف المسؤول لا العميلة،
                   -- فلا تدخل قيمة الحجز عند حساب الزيادة المدفوعة — 0367.
                   CASE WHEN l.operation_type = 'treatment'
                        THEN GREATEST(r.booked_qty * r.unit_price
                                      - COALESCE(t.value, 0), 0)
                        ELSE 0 END AS treatment_value,
                   bb.paid_amount AS booking_paid,
                   bb.settled_amount AS booking_settled,
                   bb.settlement_adjustment_amount AS booking_settlement_adjustment,
                   bb.supplement_amount AS booking_supplement,
                   bb.non_due_amount AS booking_non_due,
                   bb.opening_executed_due_amount AS booking_executed_due
            FROM v_customer_reservations r
            LEFT JOIN v_customer_line_paid u
                   ON u.booking_line_id = r.booking_line_id
                   AND u.branch_id = r.branch_id AND u.customer_id = r.customer_id
            JOIN booking_lines l ON l.id = r.booking_line_id
            JOIN bookings bk ON bk.id = r.booking_id
            JOIN v_customer_booking_balances bb ON bb.booking_id = r.booking_id
            LEFT JOIN transfer_out t
                   ON t.source_booking_line_id = r.booking_line_id
            WHERE r.branch_id = @branchId AND r.customer_id = ANY(@customerIds)
              -- حجز الموعد لا يدخل رصيد الخدمات أبداً: مصدر appointment،
              -- ومعه الموعد القديم manual بوقت بداية (مسعّراً كان أو لا)
              -- كما تعرّفه شاشة «حجز موعد» نفسها.
              AND bk.source <> 'appointment' AND bk.starts_at IS NULL
        ), booking_excess AS (
            SELECT booking_id,
                   GREATEST(MAX(booking_paid)
                            - (SUM(retained_value) - SUM(treatment_value))
                            - MAX(booking_executed_due)
                            - MAX(booking_settled)
                            + MAX(booking_settlement_adjustment)
                            - MAX(booking_supplement)
                            - MAX(booking_non_due), 0) AS excess,
                   SUM(retained_value) AS retained_total,
                   COUNT(*) AS line_count
            FROM lines
            GROUP BY booking_id
        ), calc AS (
            SELECT l.customer_id, l.booking_id, l.booking_no, l.booking_date,
                   l.booking_line_id, l.item_id, l.item_code, l.item_name,
                   l.unit_price, l.remaining_qty,
                   ROUND(l.uncollected_value, 2) AS uncollected_amount,
                   LEAST(l.remaining_value,
                         GREATEST(l.paid_amount - l.executed_value, 0))
                   + CASE WHEN e.retained_total > 0
                          THEN ROUND(e.excess * l.retained_value
                                     / e.retained_total, 2)
                          ELSE ROUND(e.excess / e.line_count, 2)
                     END AS due_to_customer_raw,
                   CASE WHEN e.retained_total > 0
                        THEN ROUND(e.excess * l.retained_value
                                   / e.retained_total, 2)
                        ELSE ROUND(e.excess / e.line_count, 2)
                   END AS overpaid_amount
            FROM lines l
            JOIN booking_excess e ON e.booking_id = l.booking_id
        ), balance_lines AS (
            SELECT customer_id, booking_id, booking_no, booking_date,
                   booking_line_id, item_id, item_code, item_name, unit_price,
                   remaining_qty, uncollected_amount, overpaid_amount,
                   ROUND(due_to_customer_raw, 2) AS due_to_customer
            FROM calc
            -- نفس «خدمات ما زالت مفتوحة» في الشاشة، مضافاً إليها الزيادة
            -- المدفوعة وحدها (كمية صفر وغير محصل صفر لكن للعميل مبلغ).
            WHERE remaining_qty <> 0 OR uncollected_amount <> 0
               OR ROUND(due_to_customer_raw, 2) <> 0
        )
        """;

    /// <summary>سطور الرصيد المكونة لعميل أو أكثر في فرع واحد.</summary>
    public const string LinesSelect = CalcCte + """
        SELECT customer_id AS CustomerId, booking_id AS BookingId,
               booking_no AS BookingNo, booking_date AS BookingDate,
               booking_line_id AS BookingLineId, item_id AS ItemId,
               item_code AS ItemCode, item_name AS ItemName,
               unit_price AS UnitPrice, remaining_qty AS RemainingQty,
               uncollected_amount AS UncollectedAmount,
               overpaid_amount AS OverpaidAmount,
               due_to_customer AS DueToCustomer
        FROM balance_lines
        ORDER BY item_name, item_code, booking_date, booking_no
        """;

    /// <summary>تجميع سطور الحجوزات إلى صف خدمة واحد كما يعرضه الحوار.</summary>
    public static IReadOnlyList<CustomerServiceBalanceRow> Aggregate(
        IEnumerable<CustomerServiceBalanceLine> lines) =>
        lines.GroupBy(l => (l.ItemId, l.ItemCode, l.ItemName))
            .Select(g => new CustomerServiceBalanceRow
            {
                ItemId = g.Key.ItemId,
                ItemCode = g.Key.ItemCode,
                ItemName = g.Key.ItemName,
                RemainingQty = g.Sum(l => l.RemainingQty),
                DueToCustomer = Math.Round(g.Sum(l => l.DueToCustomer), 2),
                DueFromCustomer = Math.Round(g.Sum(l => l.UncollectedAmount), 2),
                OverpaidAmount = Math.Round(g.Sum(l => l.OverpaidAmount), 2)
            })
            .OrderBy(r => r.ItemName).ThenBy(r => r.ItemCode)
            .ToList();
}
