-- 0374 — «ملحق جلسة»: بلصات ومبلغ إضافيان على جلسة منفذة أصلاً.
-- الملحق سطر تنفيذ نوعه SUPPLEMENT بكمية صفر (لا يغيّر الكمية المتبقية ولا
-- قيمة الحجز المكتوبة)، وإيراده وبلصاته على نفس الخدمة والدكتور والجهاز
-- وتاريخ الجلسة الأصلية. مبلغه استحقاق على الحجز يزيد المستحق حتى يُسدَّد
-- بإيصال مرتبط به أو بالتحصيل العادي، فيدخل عرضي المستحق أدناه حدًّا
-- مستقلاً (supplement_amount) لا إعادة كتابة لقيمة الحجز. سداد الملحق يدخل
-- المدفوع فيرجع المستحق صفراً، وزيادة المدفوع فوق قيمة السطر تقابله في
-- غير المحصل فلا يظهر رصيد للعميلة. قيمة الحجز الفعّالة في شاشة الخدمات
-- المحجوزة تستبعد تنفيذ الملحق فتبقى كما هي. القديم بلا ملحق لا يتغير،
-- ولقطات الشفتات المعتمدة المجمدة لا تُمس.

ALTER TABLE booking_executions DROP CONSTRAINT IF EXISTS ck_booking_executions_type;
ALTER TABLE booking_executions ADD CONSTRAINT ck_booking_executions_type
    CHECK (execution_type IN ('ORIGINAL', 'REVERSAL', 'ADJUSTED', 'SUPPLEMENT'));

CREATE TABLE IF NOT EXISTS booking_session_supplements (
    id uuid PRIMARY KEY,
    booking_id uuid NOT NULL REFERENCES bookings(id) ON DELETE RESTRICT,
    booking_line_id uuid NOT NULL REFERENCES booking_lines(id) ON DELETE RESTRICT,
    original_execution_id uuid NOT NULL REFERENCES booking_executions(id) ON DELETE RESTRICT,
    original_execution_line_id uuid NOT NULL
        REFERENCES booking_execution_lines(id) ON DELETE RESTRICT,
    execution_id uuid NOT NULL UNIQUE REFERENCES booking_executions(id) ON DELETE RESTRICT,
    execution_line_id uuid NOT NULL UNIQUE
        REFERENCES booking_execution_lines(id) ON DELETE RESTRICT,
    voucher_id uuid REFERENCES vouchers(id) ON DELETE SET NULL,
    branch_id uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    customer_id uuid NOT NULL REFERENCES customers(id) ON DELETE RESTRICT,
    amount numeric(18,2) NOT NULL CHECK (amount > 0),
    extra_pulses numeric(18,3) NOT NULL DEFAULT 0 CHECK (extra_pulses >= 0),
    reason text NOT NULL,
    status varchar(20) NOT NULL DEFAULT 'active'
        CHECK (status IN ('active', 'cancelled')),
    created_by uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    cancelled_by uuid REFERENCES users(id) ON DELETE SET NULL,
    cancelled_at timestamptz
);
CREATE INDEX IF NOT EXISTS ix_booking_session_supplements_booking
    ON booking_session_supplements (booking_id, status);
CREATE INDEX IF NOT EXISTS ix_booking_session_supplements_line
    ON booking_session_supplements (booking_line_id, status);
CREATE INDEX IF NOT EXISTS ix_booking_session_supplements_voucher
    ON booking_session_supplements (voucher_id);

-- سطر الملحق كميته صفر وتكلفته صفر؛ باقي الكتاب يتحققون من كمية موجبة في الكود.
ALTER TABLE booking_execution_lines
    DROP CONSTRAINT IF EXISTS ck_booking_execution_lines_quantity;
ALTER TABLE booking_execution_lines
    ADD CONSTRAINT ck_booking_execution_lines_quantity
    CHECK (quantity <> 0 OR (cost_total = 0 AND total_amount <> 0));
ALTER TABLE booking_execution_lines
    DROP CONSTRAINT IF EXISTS ck_booking_execution_lines_cost_total;
ALTER TABLE booking_execution_lines
    ADD CONSTRAINT ck_booking_execution_lines_cost_total
    CHECK ((quantity > 0 AND cost_total >= 0)
           OR (quantity < 0 AND cost_total <= 0)
           OR (quantity = 0 AND cost_total = 0));
-- عكس الملحق كميته صفر وبلصاته سالبة.
ALTER TABLE booking_execution_lines
    DROP CONSTRAINT IF EXISTS ck_booking_execution_lines_meter_units;
ALTER TABLE booking_execution_lines
    ADD CONSTRAINT ck_booking_execution_lines_meter_units
    CHECK (meter_units >= 0 OR quantity <= 0);

DROP VIEW IF EXISTS v_customer_line_paid;
DROP VIEW IF EXISTS v_customer_booking_balances;

CREATE VIEW v_customer_booking_balances AS
SELECT b.id AS booking_id,
       b.branch_id AS branch_id,
       b.customer_id AS customer_id,
       b.doc_no AS booking_no,
       b.status AS status,
       b.booking_date AS booking_date,
       b.source AS source,
       b.total_amount AS total_amount,
       b.opening_executed_due_amount AS opening_executed_due_amount,
       b.settled_amount AS settled_amount,
       COALESCE(st.settlement_adjustment_amount, 0) AS settlement_adjustment_amount,
       COALESCE(su.supplement_amount, 0) AS supplement_amount,
       COALESCE(cl.non_due_amount, 0) AS non_due_amount,
       COALESCE(tr.treatment_amount, 0) AS treatment_amount,
       (b.deposit_amount + COALESCE(p.paid_amount, 0)
        + a.transferred_in_amount - a.transferred_out_amount) AS paid_amount,
       a.transferred_in_amount,
       a.transferred_out_amount,
       a.transfer_out_value,
       a.cash_transferred_in_amount,
       a.cash_transferred_out_amount,
       GREATEST(b.total_amount + COALESCE(su.supplement_amount, 0)
                + b.opening_executed_due_amount
                - (b.deposit_amount + COALESCE(p.paid_amount, 0)
                   + a.transferred_in_amount - a.transferred_out_amount)
                - b.settled_amount + COALESCE(st.settlement_adjustment_amount, 0)
                - COALESCE(cl.non_due_amount, 0)
                - COALESCE(tr.treatment_amount, 0)
                - a.transfer_out_value, 0) AS remaining_amount,
       (SELECT string_agg(DISTINCT i.name_ar, ' • ')
        FROM booking_lines l JOIN items i ON i.id = l.item_id
        WHERE l.booking_id = b.id) AS items,
       (SELECT string_agg(DISTINCT i.name_ar, ' • ')
        FROM booking_lines l JOIN items i ON i.id = l.item_id
        WHERE l.booking_id = b.id AND i.item_type = 'SERVICE') AS services
FROM bookings b
LEFT JOIN LATERAL (
    SELECT COALESCE(SUM(a.paid_amount) FILTER
               (WHERE a.target_booking_id = b.id), 0) AS transferred_in_amount,
           COALESCE(SUM(a.paid_amount) FILTER
               (WHERE a.source_booking_id = b.id), 0) AS transferred_out_amount,
           COALESCE(SUM(a.transfer_value) FILTER
               (WHERE a.source_booking_id = b.id), 0) AS transfer_out_value,
           COALESCE(SUM(a.cash_paid_amount) FILTER
               (WHERE a.target_booking_id = b.id), 0) AS cash_transferred_in_amount,
           COALESCE(SUM(a.cash_paid_amount) FILTER
               (WHERE a.source_booking_id = b.id), 0) AS cash_transferred_out_amount
    FROM service_transfer_paid_allocations a
    WHERE a.status = 'active'
      AND (a.source_booking_id = b.id OR a.target_booking_id = b.id)
) a ON TRUE
LEFT JOIN LATERAL (
    SELECT SUM(amount) AS non_due_amount
    FROM external_doctor_booking_closures
    WHERE booking_id = b.id
) cl ON TRUE
LEFT JOIN LATERAL (
    SELECT SUM(total_amount) AS treatment_amount
    FROM booking_lines
    WHERE booking_id = b.id AND operation_type = 'treatment'
) tr ON TRUE
LEFT JOIN LATERAL (
    SELECT SUM(amount) AS paid_amount
    FROM booking_payments
    WHERE booking_id = b.id
) p ON TRUE
LEFT JOIN LATERAL (
    SELECT SUM(refund_amount + revenue_adjustment) AS settlement_adjustment_amount
    FROM customer_account_settlement_lines
    WHERE booking_id = b.id
) st ON TRUE
LEFT JOIN LATERAL (
    SELECT SUM(amount) AS supplement_amount
    FROM booking_session_supplements
    WHERE booking_id = b.id AND status = 'active'
) su ON TRUE
WHERE b.status NOT IN ('draft', 'cancelled', 'reversed')
  AND b.source <> 'appointment';

COMMENT ON VIEW v_customer_booking_balances IS
    'رصيد الحجز المؤكد الموحد شاملاً الرصيد المدفوع المنقول وحصة الدكتور غير المستحقة وقيمة السطور العلاجية المحملة على الموظف المسؤول، بلا appointment وبلا draft — تجميع لكل حجز على حدة، شاملاً أثر التسويات الجزئية (0374).';

CREATE VIEW v_customer_line_paid AS
SELECT l.id AS booking_line_id, b.id AS booking_id, b.branch_id, b.customer_id,
       b.doc_no AS booking_no, b.booking_date, l.item_id, i.code AS item_code,
       i.name_ar AS item_name, b.notes AS booking_notes,
       l.quantity AS booked_qty,
       (GREATEST(l.delivered_qty, l.invoiced_qty) + l.transferred_qty + l.settled_qty)
           AS consumed_qty,
       l.reserved_qty AS remaining_qty, l.unit_price, l.settled_qty,
       alloc.paid_amount, alloc.non_due_amount, alloc.treatment_amount,
       COALESCE(st.settlement_adjustment_amount, 0) AS settlement_adjustment_amount,
       COALESCE(su.supplement_amount, 0) AS supplement_amount,
       -- السطر المقفل كله بالتسوية لا مستحق عليه؛ أما الجزئي فمستحق باقيه
       -- قيمة السطر ناقص المسدد وقيمة المسوّى زائد أثر التسوية الفعلي — 0374.
       CASE WHEN l.reserved_qty = 0 AND l.settled_qty > 0
                 AND alloc.executed_due_amount <= alloc.excess_paid_amount
            THEN 0
            ELSE GREATEST(alloc.retained_value - alloc.paid_amount
                          - l.settled_qty * l.unit_price
                          + COALESCE(st.settlement_adjustment_amount, 0)
                          - alloc.non_due_amount - alloc.treatment_amount
                          + COALESCE(su.supplement_amount, 0)
                          + alloc.executed_due_amount
                          - alloc.excess_paid_amount, 0)
       END AS uncollected_value
FROM bookings b
JOIN booking_lines l ON l.booking_id = b.id
JOIN items i ON i.id = l.item_id
JOIN v_customer_booking_balances bb ON bb.booking_id = b.id
LEFT JOIN LATERAL (
    SELECT SUM(a.transfer_value) AS value
    FROM service_transfer_paid_allocations a
    WHERE a.status = 'active' AND a.source_booking_line_id = l.id
) t ON TRUE
LEFT JOIN LATERAL (
    SELECT SUM(GREATEST(l2.quantity * l2.unit_price
                        - COALESCE(t2.value, 0), 0)) AS retained_total
    FROM booking_lines l2
    LEFT JOIN LATERAL (
        SELECT SUM(a2.transfer_value) AS value
        FROM service_transfer_paid_allocations a2
        WHERE a2.status = 'active' AND a2.source_booking_line_id = l2.id
    ) t2 ON TRUE
    WHERE l2.booking_id = b.id
) rt ON TRUE
LEFT JOIN LATERAL (
    SELECT SUM(refund_amount + revenue_adjustment) AS settlement_adjustment_amount
    FROM customer_account_settlement_lines
    WHERE booking_line_id = l.id
) st ON TRUE
LEFT JOIN LATERAL (
    SELECT SUM(amount) AS supplement_amount
    FROM booking_session_supplements
    WHERE booking_line_id = l.id AND status = 'active'
) su ON TRUE
LEFT JOIN LATERAL (
    SELECT GREATEST(l.quantity * l.unit_price - COALESCE(t.value, 0), 0)
               AS retained_value,
           COALESCE(LEAST(
               GREATEST(l.quantity * l.unit_price - COALESCE(t.value, 0), 0),
               ROUND(bb.paid_amount
                     * GREATEST(l.quantity * l.unit_price
                                - COALESCE(t.value, 0), 0)
                     / NULLIF(rt.retained_total, 0), 2)), 0) AS paid_amount,
           COALESCE(LEAST(
               GREATEST(l.quantity * l.unit_price - COALESCE(t.value, 0), 0),
               ROUND(bb.non_due_amount
                     * GREATEST(l.quantity * l.unit_price
                                - COALESCE(t.value, 0), 0)
                     / NULLIF(rt.retained_total, 0), 2)), 0) AS non_due_amount,
           -- السطر العلاجي محمَّل على الموظف المسؤول: قيمته المحتفظ بها كلها
           -- تُخصم من مستحقه على العميلة — 0367.
           CASE WHEN l.operation_type = 'treatment'
                THEN GREATEST(l.quantity * l.unit_price
                              - COALESCE(t.value, 0), 0)
                ELSE 0 END AS treatment_amount,
           COALESCE(ROUND(bb.opening_executed_due_amount
                     * GREATEST(l.quantity * l.unit_price
                                - COALESCE(t.value, 0), 0)
                     / NULLIF(rt.retained_total, 0), 2),
                    bb.opening_executed_due_amount) AS executed_due_amount,
           COALESCE(ROUND(GREATEST(bb.paid_amount - rt.retained_total, 0)
                     * GREATEST(l.quantity * l.unit_price
                                - COALESCE(t.value, 0), 0)
                     / NULLIF(rt.retained_total, 0), 2),
                    GREATEST(bb.paid_amount - rt.retained_total, 0))
               AS excess_paid_amount
) alloc ON TRUE
WHERE b.status NOT IN ('draft', 'cancelled', 'reversed')
  AND b.source <> 'appointment';

COMMENT ON VIEW v_customer_line_paid IS
    'نصيب سطر الحجز المؤكد من المدفوع الصافي وحصة الدكتور غير المستحقة وقيمة السطر العلاجي المحملة على الموظف المسؤول، بلا مواعيد appointment وبلا draft — تجميع لكل حجز على حدة، شاملاً أثر التسويات الجزئية (0374).';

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
          AND be.execution_type NOT IN ('REVERSAL', 'SUPPLEMENT')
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
    'كارتة كميات العميل للخدمات المؤكدة للتنفيذ فقط، بقيمة فعّالة من آخر تنفيذ معدّل ومتبقٍ بالسعر الأصلي، بلا مواعيد appointment وبلا draft — 0325، والملحق مستبعد 0374.';
