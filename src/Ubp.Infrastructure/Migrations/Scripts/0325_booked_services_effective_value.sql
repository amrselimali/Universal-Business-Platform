-- 0325 — قيمة الخدمة المحجوزة بحسب آخر تنفيذ فعّال.
-- سعر الوحدة الأصلي يبقى للمتبقي غير المنفذ ولتعديل سعر الحجز، بينما
-- تعرض شاشة الخدمات المحجوزة قيمة فعّالة = قيمة المتبقي بالسعر الأصلي
-- + قيمة المنفذ بآخر تعديل فعّال. التنفيذ الأصلي المعكوس وسطر REVERSAL
-- لا يدخلان، ولا تتغير إيرادات الشفت أو التحصيل أو أي قيد.
-- مثال حصة الدكتور: حجز 350 نُفذ وعدّل إلى 122.50 فيظهر 122.50،
-- وحصة 227.50 المغلقة لا تظهر قيمة جلسة ولا مستحقاً.

CREATE OR REPLACE VIEW v_customer_reservations AS
WITH base AS (
    SELECT b.id                    AS booking_id,
           b.branch_id             AS branch_id,
           b.customer_id           AS customer_id,
           c.name_ar               AS customer_name,
           b.status                AS booking_status,
           b.doc_no                AS booking_no,
           b.booking_date          AS booking_date,
           b.notes                 AS booking_notes,
           b.deposit_amount        AS deposit_amount,
           b.expires_at            AS expires_at,
           l.id                    AS booking_line_id,
           l.item_id               AS item_id,
           i.code                  AS item_code,
           i.name_ar               AS item_name,
           l.warehouse_id          AS warehouse_id,
           w.name_ar               AS warehouse_name,
           l.quantity              AS booked_qty,
           l.cancelled_qty         AS cancelled_qty,
           GREATEST(l.quantity - l.cancelled_qty + LEAST(l.transferred_qty, 0), 0)::numeric
                                   AS reserved_qty,
           (GREATEST(l.delivered_qty, l.invoiced_qty) + l.transferred_qty + l.settled_qty)
                                   AS consumed_qty,
           l.settled_qty           AS settled_qty,
           l.unit_price            AS unit_price
    FROM bookings b
    JOIN booking_lines l ON l.booking_id = b.id
    JOIN customers c ON c.id = b.customer_id
    JOIN items i ON i.id = l.item_id
    JOIN warehouses w ON w.id = l.warehouse_id
    WHERE b.status NOT IN ('draft', 'cancelled', 'reversed')
      AND b.source <> 'appointment'
), calc AS (
    SELECT base.*,
           GREATEST(reserved_qty - consumed_qty, 0)::numeric AS remaining_qty,
           COALESCE(e.executed_qty, 0) AS effective_executed_qty,
           COALESCE(e.executed_value, 0) AS effective_execution_value,
           COALESCE(e.price_count, 0) AS effective_price_count,
           e.executed_unit_price AS executed_unit_price
    FROM base
    LEFT JOIN LATERAL (
        SELECT SUM(el.quantity) AS executed_qty,
               SUM(ROUND(el.quantity * el.unit_price, 2)) AS executed_value,
               COUNT(DISTINCT el.unit_price)::int AS price_count,
               CASE WHEN SUM(el.quantity) > 0
                    THEN SUM(ROUND(el.quantity * el.unit_price, 2))
                         / SUM(el.quantity)
               END AS executed_unit_price
        FROM booking_execution_lines el
        JOIN booking_executions be ON be.id = el.execution_id
        WHERE el.booking_line_id = base.booking_line_id
          AND be.status IN ('draft', 'posted')
          AND NOT COALESCE(be.is_reversed, false)
          AND be.execution_type <> 'REVERSAL'
    ) e ON true
), valued AS (
    SELECT calc.*,
           -- المنفذ بلا سطر تنفيذ فعّال (مفوتر/مسوّى/محول) يبقى بالسعر
           -- الأصلي، فلا تتغير قيمة حجز غير معدّل.
           (effective_execution_value
            + GREATEST(reserved_qty - remaining_qty - effective_executed_qty, 0)
              * unit_price)::numeric AS effective_executed_value
    FROM calc
)
SELECT booking_id, branch_id, customer_id, customer_name, booking_status, booking_no,
       booking_date, booking_notes, deposit_amount, expires_at, booking_line_id, item_id,
       item_code, item_name, warehouse_id, warehouse_name, booked_qty, reserved_qty,
       consumed_qty, settled_qty, remaining_qty, unit_price,
       (remaining_qty * unit_price)::numeric AS remaining_value,
       effective_executed_qty,
       effective_executed_value,
       executed_unit_price,
       -- الملغي يبقى داخل قيمة الحجز كما كانت تعرضها الشاشة قبل 0325؛
       -- التغيير الوحيد هو سعر الجزء المنفذ المعدّل.
       ((remaining_qty + cancelled_qty) * unit_price
        + effective_executed_value)::numeric AS effective_booking_value,
       CASE WHEN GREATEST(booked_qty, remaining_qty) > 0
            THEN ((remaining_qty + cancelled_qty) * unit_price
                  + effective_executed_value)
                 / GREATEST(booked_qty, remaining_qty)
            ELSE unit_price
       END AS effective_unit_price,
       (effective_executed_qty > 0
        AND (effective_price_count > 1
             OR (remaining_qty > 0
                 AND ABS(COALESCE(executed_unit_price, unit_price) - unit_price)
                     > 0.0000001))) AS has_effective_price_variance
FROM valued;

COMMENT ON VIEW v_customer_reservations IS
    'كارتة كميات العميل للخدمات المؤكدة للتنفيذ فقط، بقيمة فعّالة من آخر تنفيذ معدّل ومتبقٍ بالسعر الأصلي، بلا مواعيد appointment وبلا draft — 0325.';
