-- 0367 — مستحق الجلسة العلاجية لا يظهر على العميلة.
-- سطر الحجز العلاجي (operation_type='treatment') قيمته محمَّلة على الموظف
-- المسؤول (جزاء علاجي وقيد مدين حساب التحميل/دائن ذمم العميلة بالصافي عند
-- التنفيذ)، فلا يبقى مستحقًا على العميلة تشغيليًا. كان المستحق يُحسب قيمة
-- السطر ناقص المدفوع فقط، فظهرت الجلسة العلاجية «غير مسددة» في الخدمات
-- المحجوزة وأرصدة العميلة وتحصيلات مستحقة رغم تحميلها على الموظف.
-- الآن: قيمة السطر العلاجي تُخصم من مستحقه في العرضين الموحدين — على
-- مستوى الحجز بإجمالي السطور العلاجية (total_amount) من remaining_amount،
-- وعلى مستوى السطر بقيمته المحتفظ بها (retained) من uncollected_value —
-- فيظهر مستحقها صفرًا من التسجيل، منفذة أو لم تنفذ بعد، ولا تُحصَّل من
-- العميلة. لا تغيير في قيود العلاج ولا جزاء الموظف ولا إيراده، ولا في
-- كمية أو سعر أي سطر. القديم يتصحح عرضه فورًا لأن المستحق محسوب لا مخزن،
-- ولقطات الشفتات المعتمدة المجمدة لا تُمس.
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
       COALESCE(cl.non_due_amount, 0) AS non_due_amount,
       COALESCE(tr.treatment_amount, 0) AS treatment_amount,
       (b.deposit_amount + COALESCE(p.paid_amount, 0)
        + a.transferred_in_amount - a.transferred_out_amount) AS paid_amount,
       a.transferred_in_amount,
       a.transferred_out_amount,
       a.transfer_out_value,
       a.cash_transferred_in_amount,
       a.cash_transferred_out_amount,
       GREATEST(b.total_amount + b.opening_executed_due_amount
                - (b.deposit_amount + COALESCE(p.paid_amount, 0)
                   + a.transferred_in_amount - a.transferred_out_amount)
                - b.settled_amount - COALESCE(cl.non_due_amount, 0)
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
WHERE b.status NOT IN ('draft', 'cancelled', 'reversed')
  AND b.source <> 'appointment';

COMMENT ON VIEW v_customer_booking_balances IS
    'رصيد الحجز المؤكد الموحد شاملاً الرصيد المدفوع المنقول وحصة الدكتور غير المستحقة وقيمة السطور العلاجية المحملة على الموظف المسؤول، بلا appointment وبلا draft — تجميع لكل حجز على حدة (0367).';

CREATE VIEW v_customer_line_paid AS
SELECT l.id AS booking_line_id, b.id AS booking_id, b.branch_id, b.customer_id,
       b.doc_no AS booking_no, b.booking_date, l.item_id, i.code AS item_code,
       i.name_ar AS item_name, b.notes AS booking_notes,
       l.quantity AS booked_qty,
       (GREATEST(l.delivered_qty, l.invoiced_qty) + l.transferred_qty + l.settled_qty)
           AS consumed_qty,
       l.reserved_qty AS remaining_qty, l.unit_price, l.settled_qty,
       alloc.paid_amount, alloc.non_due_amount, alloc.treatment_amount,
       CASE WHEN l.settled_qty > 0 AND alloc.executed_due_amount <= alloc.excess_paid_amount
            THEN 0
            ELSE GREATEST(alloc.retained_value - alloc.paid_amount
                          - alloc.non_due_amount - alloc.treatment_amount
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
    'نصيب سطر الحجز المؤكد من المدفوع الصافي وحصة الدكتور غير المستحقة وقيمة السطر العلاجي المحملة على الموظف المسؤول، بلا مواعيد appointment وبلا draft — تجميع لكل حجز على حدة (0367).';
