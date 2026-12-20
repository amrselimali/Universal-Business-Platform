-- 0322 — موعد الحجز اليدوي المسودة ليس رصيد خدمة للتنفيذ
-- ----------------------------------------------------------------------------
-- شاشة «حجز موعد» للمواعيد فقط، وشاشة «الخدمات المحجوزة» لحجوزات الخدمات
-- القابلة للتنفيذ فقط، والاثنان مختلفان. تأكيد الموعد لا يحوّله إلى رصيد
-- خدمة؛ لذلك له مصدر appointment مستقل ويُستبعد من عروض الرصيد الثلاثة
-- التي تتغذى منها الخدمات المحجوزة ورصيد العميل ولقطة الشفت وكشف التسوية
-- والتحصيل، مسودة كان أو مؤكداً. كذلك تُستبعد أي مسودة حجز خدمة قبل تأكيدها.
-- لا حذف ولا تأكيد ولا إلغاء للمسودات الحالية.

DROP VIEW IF EXISTS v_customer_line_paid;
DROP VIEW IF EXISTS v_customer_booking_balances;
DROP VIEW IF EXISTS v_customer_reservations;

ALTER TABLE bookings ALTER COLUMN source TYPE varchar(20);
ALTER TABLE bookings DROP CONSTRAINT IF EXISTS bookings_source_check;
ALTER TABLE bookings ADD CONSTRAINT bookings_source_check
    CHECK (source IN ('manual', 'appointment', 'settlement', 'pos', 'transfer', 'opening'));

-- المواعيد القائمة قبل فصل المصدر: manual بوقت بداية وقيمة صفر من حوار الموعد
-- (الخدمة بكمية 1 وسعر 0). الحجز اليدوي المسعّر بوقت يبقى حجز خدمة manual.
UPDATE bookings
SET source = 'appointment'
WHERE source = 'manual'
  AND starts_at IS NOT NULL
  AND total_amount = 0
  AND deposit_amount = 0;

CREATE VIEW v_customer_reservations AS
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
)
SELECT booking_id, branch_id, customer_id, customer_name, booking_status, booking_no,
       booking_date, booking_notes, deposit_amount, expires_at, booking_line_id, item_id,
       item_code, item_name, warehouse_id, warehouse_name, booked_qty, reserved_qty,
       consumed_qty, settled_qty,
       GREATEST(reserved_qty - consumed_qty, 0)::numeric AS remaining_qty,
       unit_price,
       (GREATEST(reserved_qty - consumed_qty, 0) * unit_price)::numeric AS remaining_value
FROM base;

COMMENT ON VIEW v_customer_reservations IS
    'كارتة كميات العميل للخدمات المؤكدة للتنفيذ فقط، بلا مواعيد appointment وبلا draft — 0322.';

CREATE VIEW v_customer_booking_balances AS
WITH allocations AS (
    SELECT b.id AS booking_id,
           COALESCE(SUM(a.paid_amount) FILTER
               (WHERE a.target_booking_id = b.id), 0) AS transferred_in_amount,
           COALESCE(SUM(a.paid_amount) FILTER
               (WHERE a.source_booking_id = b.id), 0) AS transferred_out_amount,
           COALESCE(SUM(a.transfer_value) FILTER
               (WHERE a.source_booking_id = b.id), 0) AS transfer_out_value,
           COALESCE(SUM(a.cash_paid_amount) FILTER
               (WHERE a.target_booking_id = b.id), 0) AS cash_transferred_in_amount,
           COALESCE(SUM(a.cash_paid_amount) FILTER
               (WHERE a.source_booking_id = b.id), 0) AS cash_transferred_out_amount
    FROM bookings b
    LEFT JOIN service_transfer_paid_allocations a
           ON a.status = 'active'
          AND (a.source_booking_id = b.id OR a.target_booking_id = b.id)
    GROUP BY b.id
)
SELECT b.id AS booking_id,
       b.branch_id AS branch_id,
       b.customer_id AS customer_id,
       b.doc_no AS booking_no,
       b.status AS status,
       b.booking_date AS booking_date,
       b.source AS source,
       b.total_amount AS total_amount,
       b.settled_amount AS settled_amount,
       (b.deposit_amount + COALESCE(p.paid_amount, 0)
        + a.transferred_in_amount - a.transferred_out_amount) AS paid_amount,
       a.transferred_in_amount,
       a.transferred_out_amount,
       a.transfer_out_value,
       a.cash_transferred_in_amount,
       a.cash_transferred_out_amount,
       GREATEST(b.total_amount
                - (b.deposit_amount + COALESCE(p.paid_amount, 0)
                   + a.transferred_in_amount - a.transferred_out_amount)
                - b.settled_amount - a.transfer_out_value, 0) AS remaining_amount,
       (SELECT string_agg(DISTINCT i.name_ar, ' • ')
        FROM booking_lines l JOIN items i ON i.id = l.item_id
        WHERE l.booking_id = b.id) AS items,
       (SELECT string_agg(DISTINCT i.name_ar, ' • ')
        FROM booking_lines l JOIN items i ON i.id = l.item_id
        WHERE l.booking_id = b.id AND i.item_type = 'SERVICE') AS services
FROM bookings b
JOIN allocations a ON a.booking_id = b.id
LEFT JOIN (
    SELECT booking_id, SUM(amount) AS paid_amount
    FROM booking_payments GROUP BY booking_id
) p ON p.booking_id = b.id
WHERE b.status NOT IN ('draft', 'cancelled', 'reversed')
  AND b.source <> 'appointment';

COMMENT ON VIEW v_customer_booking_balances IS
    'رصيد الحجز المؤكد الموحد شاملاً الرصيد المدفوع المنقول، بلا appointment وبلا draft — 0322.';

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
    WHERE b.status NOT IN ('draft', 'cancelled', 'reversed')
      AND b.source <> 'appointment'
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
    'نصيب سطر الحجز المؤكد من المدفوع الصافي، بلا مواعيد appointment وبلا draft — 0322.';
