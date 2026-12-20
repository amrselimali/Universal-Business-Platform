-- 0324 — حصة الدكتور الخارجي غير المستحقة على العميل.
-- قيمة الحجز إجمالية (350 مثلاً) بينما التنفيذ الفعّال وإيراد الشفت هو مبلغ
-- التسوية الصحيح (122.50). الفرق (227.50) حصة غير مستحقة على الدكتور،
-- لا دفعة ولا تحصيل إضافي ولا تغيير في الإيراد أو الخزينة. يُسجَّل إغلاقها
-- لكل شفت وحجز حتى لا تظهر مستحقة في الخدمات المحجوزة وتحصيلات مستحقة
-- ورصيد العميل وتقرير الشفت، ودون سداد وهمي في booking_payments.
CREATE TABLE IF NOT EXISTS external_doctor_booking_closures (
    id uuid PRIMARY KEY,
    shift_id uuid NOT NULL REFERENCES cashier_shifts(id),
    booking_id uuid NOT NULL REFERENCES bookings(id),
    amount numeric(18,2) NOT NULL CHECK (amount >= 0),
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_external_doctor_booking_closures_shift_booking
        UNIQUE (shift_id, booking_id)
);
CREATE INDEX IF NOT EXISTS ix_external_doctor_booking_closures_booking
    ON external_doctor_booking_closures (booking_id);

COMMENT ON TABLE external_doctor_booking_closures IS
    'إغلاق حصة الدكتور الخارجي غير المستحقة على العميل لكل شفت وحجز — 0324';

DROP VIEW IF EXISTS v_customer_line_paid;
DROP VIEW IF EXISTS v_customer_booking_balances;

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
), closures AS (
    SELECT booking_id, SUM(amount) AS non_due_amount
    FROM external_doctor_booking_closures
    GROUP BY booking_id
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
       COALESCE(cl.non_due_amount, 0) AS non_due_amount,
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
                - b.settled_amount - COALESCE(cl.non_due_amount, 0)
                - a.transfer_out_value, 0) AS remaining_amount,
       (SELECT string_agg(DISTINCT i.name_ar, ' • ')
        FROM booking_lines l JOIN items i ON i.id = l.item_id
        WHERE l.booking_id = b.id) AS items,
       (SELECT string_agg(DISTINCT i.name_ar, ' • ')
        FROM booking_lines l JOIN items i ON i.id = l.item_id
        WHERE l.booking_id = b.id AND i.item_type = 'SERVICE') AS services
FROM bookings b
JOIN allocations a ON a.booking_id = b.id
LEFT JOIN closures cl ON cl.booking_id = b.id
LEFT JOIN (
    SELECT booking_id, SUM(amount) AS paid_amount
    FROM booking_payments GROUP BY booking_id
) p ON p.booking_id = b.id
WHERE b.status NOT IN ('draft', 'cancelled', 'reversed')
  AND b.source <> 'appointment';

COMMENT ON VIEW v_customer_booking_balances IS
    'رصيد الحجز المؤكد الموحد شاملاً الرصيد المدفوع المنقول وحصة الدكتور غير المستحقة، بلا appointment وبلا draft — 0324.';

CREATE VIEW v_customer_line_paid AS
WITH paid_totals AS (
    SELECT booking_id, paid_amount AS paid_total, non_due_amount AS non_due_total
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
                     / NULLIF(rt.retained_total, 0), 2)), 0) AS paid_amount,
           COALESCE(LEAST(r.retained_value,
               ROUND(pt.non_due_total * r.retained_value
                     / NULLIF(rt.retained_total, 0), 2)), 0) AS non_due_amount
    FROM lines r
    JOIN paid_totals pt ON pt.booking_id = r.booking_id
    JOIN retained_totals rt ON rt.booking_id = r.booking_id
)
SELECT booking_line_id, booking_id, branch_id, customer_id, booking_no,
       booking_date, item_id, item_code, item_name, booking_notes,
       booked_qty, consumed_qty, remaining_qty, unit_price, settled_qty,
       paid_amount, non_due_amount,
       CASE WHEN settled_qty > 0 THEN 0
            ELSE GREATEST(retained_value - paid_amount - non_due_amount, 0)
       END AS uncollected_value
FROM allocated;

COMMENT ON VIEW v_customer_line_paid IS
    'نصيب سطر الحجز المؤكد من المدفوع الصافي وحصة الدكتور غير المستحقة، بلا مواعيد appointment وبلا draft — 0324.';
