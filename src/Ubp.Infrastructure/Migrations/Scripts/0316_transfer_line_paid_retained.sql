-- نصيب سطر الحجز من المدفوع الصافي يوزع على القيمة المحتفظ بها بعد
-- التحويلات الصادرة، لا على قيمة الأسطر الأصلية، حتى يجمع غير المحصل
-- على الأسطر إلى متبقي الحجز الموحد في الحجوزات متعددة الأسطر — 0316.
DROP VIEW IF EXISTS v_customer_line_paid;
CREATE VIEW v_customer_line_paid AS
WITH paid_totals AS (
    SELECT booking_id, paid_amount AS paid_total
    FROM v_customer_booking_balances
), transfer_out AS (
    SELECT source_booking_line_id, SUM(transfer_value) AS value
    FROM service_transfer_paid_allocations
    WHERE status = 'active'
    GROUP BY source_booking_line_id
), lines AS (
    SELECT b.id AS booking_id, b.branch_id, b.customer_id, b.doc_no AS booking_no,
           b.booking_date, l.id AS booking_line_id, l.item_id, i.code AS item_code,
           i.name_ar AS item_name, b.notes AS booking_notes,
           l.quantity AS booked_qty,
           (GREATEST(l.delivered_qty, l.invoiced_qty) + l.transferred_qty + l.settled_qty)
               AS consumed_qty,
           l.reserved_qty AS remaining_qty, l.unit_price, l.settled_qty,
           GREATEST(l.quantity * l.unit_price - COALESCE(t.value, 0), 0) AS retained_value
    FROM bookings b
    JOIN booking_lines l ON l.booking_id = b.id
    JOIN items i ON i.id = l.item_id
    LEFT JOIN transfer_out t ON t.source_booking_line_id = l.id
    WHERE b.status NOT IN ('cancelled', 'reversed')
), retained_totals AS (
    SELECT booking_id, SUM(retained_value) AS retained_total
    FROM lines GROUP BY booking_id
), allocated AS (
    SELECT r.*,
           COALESCE(LEAST(r.retained_value,
               ROUND(pt.paid_total * r.retained_value
                     / NULLIF(rt.retained_total, 0), 2)), 0) AS paid_amount
    FROM lines r
    JOIN paid_totals pt ON pt.booking_id = r.booking_id
    JOIN retained_totals rt ON rt.booking_id = r.booking_id
)
SELECT booking_line_id, booking_id, branch_id, customer_id, booking_no,
       booking_date, item_id, item_code, item_name, booking_notes,
       booked_qty, consumed_qty, remaining_qty, unit_price, settled_qty,
       paid_amount,
       CASE WHEN settled_qty > 0 THEN 0
            ELSE GREATEST(retained_value - paid_amount, 0)
       END AS uncollected_value
FROM allocated;

COMMENT ON VIEW v_customer_line_paid IS
    'نصيب كل سطر من المدفوع الصافي موزعًا على القيمة المحتفظ بها بعد التحويل — 0316.';
