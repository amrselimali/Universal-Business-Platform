-- 0315 — تحويل الخدمات كنقل رصيد مدفوع
-- ---------------------------------------------------------------------------
-- التحويل ينقل الاستحقاق والرصيد المدفوع المقابل معاً من إنشاء المسودة، فلا
-- تظهر المستلمة مدينة ولا يمكن تحصيل القيمة منها مرة ثانية. التخصيص مرتبط
-- بسطر التحويل والحجزين وسطرَيهما، وهو مصدر الحقيقة لمعادلة المتبقي الموحدة:
--   المدفوع الصافي = العربون + مدفوعات الحجز + تحويلات مدفوعة واردة
--                    − تحويلات مدفوعة صادرة
--   المتبقي = الإجمالي − المدفوع الصافي − التسوية − قيمة التحويلات الصادرة
-- (بحد أدنى صفر). الحالات القديمة بلا تخصيص لا تُعدَّل هنا؛ تُصلح بأداة
-- معاينة وتطبيق من شاشة تسويات حسابات العملاء، دون حذف أي مستند أو قيد.

-- قيود التصحيح والعكس مصدرها مستقل حتى لا تصطدم بالقيد الأصلي في
-- ux_journal_entries_source، مع بقاء source_id هو التحويل الأصلي.
ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'service_transfer_correction', 'service_transfer_reversal',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment',
                           'employee_penalty', 'treasury_shortage',
                           'booking_price_adjustment', 'payroll', 'payroll_payment',
                           'employee_session', 'booking_charge', 'purchase_return',
                           'employee_expense'));

ALTER TABLE service_transfers
    DROP CONSTRAINT IF EXISTS service_transfers_status_check;
ALTER TABLE service_transfers
    ADD CONSTRAINT service_transfers_status_check
        CHECK (status IN ('draft', 'posted', 'reversed'));
ALTER TABLE service_transfers
    ADD COLUMN IF NOT EXISTS reversed_at timestamptz,
    ADD COLUMN IF NOT EXISTS reversed_by uuid REFERENCES users(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS reverse_reason varchar(500),
    ADD COLUMN IF NOT EXISTS reversal_journal_entry_id uuid
        REFERENCES journal_entries(id) ON DELETE SET NULL;

ALTER TABLE service_transfer_lines
    ADD COLUMN IF NOT EXISTS target_booking_line_id uuid
        REFERENCES booking_lines(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS net_amount numeric(18,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS tax_amount numeric(18,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS paid_amount numeric(18,2) NOT NULL DEFAULT 0
        CHECK (paid_amount >= 0),
    ADD COLUMN IF NOT EXISTS cash_paid_amount numeric(18,2) NOT NULL DEFAULT 0
        CHECK (cash_paid_amount >= 0);

CREATE TABLE IF NOT EXISTS service_transfer_paid_allocations (
    id                          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    transfer_line_id            uuid NOT NULL UNIQUE
                                REFERENCES service_transfer_lines(id) ON DELETE CASCADE,
    source_booking_id           uuid NOT NULL REFERENCES bookings(id) ON DELETE RESTRICT,
    target_booking_id           uuid NOT NULL REFERENCES bookings(id) ON DELETE RESTRICT,
    source_booking_line_id      uuid NOT NULL REFERENCES booking_lines(id) ON DELETE RESTRICT,
    target_booking_line_id      uuid NOT NULL REFERENCES booking_lines(id) ON DELETE RESTRICT,
    transfer_value              numeric(18,2) NOT NULL CHECK (transfer_value >= 0),
    paid_amount                 numeric(18,2) NOT NULL CHECK (paid_amount >= 0),
    cash_paid_amount            numeric(18,2) NOT NULL DEFAULT 0
                                CHECK (cash_paid_amount >= 0),
    status                      varchar(10) NOT NULL DEFAULT 'active'
                                CHECK (status IN ('active', 'reversed')),
    is_repair                   boolean NOT NULL DEFAULT false,
    repaired_at                 timestamptz,
    repaired_by                 uuid REFERENCES users(id) ON DELETE SET NULL,
    original_journal_entry_id   uuid REFERENCES journal_entries(id) ON DELETE SET NULL,
    correction_journal_entry_id uuid REFERENCES journal_entries(id) ON DELETE SET NULL,
    repair_note                 varchar(500),
    reversed_at                 timestamptz,
    reversed_by                 uuid REFERENCES users(id) ON DELETE SET NULL,
    reversal_journal_entry_id   uuid REFERENCES journal_entries(id) ON DELETE SET NULL,
    created_at                  timestamptz NOT NULL DEFAULT now(),
    created_by                  uuid REFERENCES users(id) ON DELETE SET NULL,
    CONSTRAINT ck_transfer_allocation_paid
        CHECK (paid_amount <= transfer_value AND cash_paid_amount <= paid_amount)
);

CREATE INDEX IF NOT EXISTS ix_transfer_alloc_source_booking
    ON service_transfer_paid_allocations (source_booking_id) WHERE status = 'active';
CREATE INDEX IF NOT EXISTS ix_transfer_alloc_target_booking
    ON service_transfer_paid_allocations (target_booking_id) WHERE status = 'active';
CREATE INDEX IF NOT EXISTS ix_transfer_alloc_source_line
    ON service_transfer_paid_allocations (source_booking_line_id) WHERE status = 'active';
CREATE INDEX IF NOT EXISTS ix_transfer_alloc_target_line
    ON service_transfer_paid_allocations (target_booking_line_id) WHERE status = 'active';

COMMENT ON TABLE service_transfer_paid_allocations IS
    'تخصيص الرصيد المدفوع المنقول مع كل سطر تحويل خدمات — 0315.';

-- رصيد الحجز الموحد: paid_amount هو المدفوع الصافي المحتفظ به في الحجز.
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
WHERE b.status NOT IN ('cancelled', 'reversed');

COMMENT ON VIEW v_customer_booking_balances IS
    'رصيد الحجز الموحد شاملاً الرصيد المدفوع المنقول وارداً وصادراً — 0315.';

-- نصيب السطر من المدفوع الصافي؛ السطر المسوّى غير المحصل = صفر كما في 0103.
DROP VIEW IF EXISTS v_customer_line_paid;
CREATE VIEW v_customer_line_paid AS
WITH paid_totals AS (
    SELECT booking_id, total_amount, paid_amount AS paid_total
    FROM v_customer_booking_balances
), transfer_out AS (
    SELECT source_booking_line_id, SUM(transfer_value) AS value
    FROM service_transfer_paid_allocations
    WHERE status = 'active'
    GROUP BY source_booking_line_id
)
SELECT r.booking_line_id, r.booking_id, r.branch_id, r.customer_id, r.booking_no,
       r.booking_date, r.item_id, r.item_code, r.item_name, r.booking_notes,
       r.booked_qty, r.consumed_qty, r.remaining_qty, r.unit_price, r.settled_qty,
       COALESCE(LEAST(GREATEST(r.booked_qty * r.unit_price
                                - COALESCE(t.value, 0), 0),
             ROUND(pt.paid_total * (r.booked_qty * r.unit_price)
                   / NULLIF(pt.total_amount, 0), 2)), 0) AS paid_amount,
       CASE WHEN r.settled_qty > 0 THEN 0
            ELSE GREATEST(r.booked_qty * r.unit_price - COALESCE(t.value, 0)
                 - COALESCE(LEAST(GREATEST(r.booked_qty * r.unit_price
                                           - COALESCE(t.value, 0), 0),
                     ROUND(pt.paid_total * (r.booked_qty * r.unit_price)
                           / NULLIF(pt.total_amount, 0), 2)), 0), 0)
       END AS uncollected_value
FROM (SELECT b.id AS booking_id, b.branch_id, b.customer_id, b.doc_no AS booking_no,
             b.booking_date, l.id AS booking_line_id, l.item_id, i.code AS item_code,
             i.name_ar AS item_name, b.notes AS booking_notes,
             l.quantity AS booked_qty,
             (GREATEST(l.delivered_qty, l.invoiced_qty) + l.transferred_qty + l.settled_qty)
                 AS consumed_qty,
             l.reserved_qty AS remaining_qty, l.unit_price, l.settled_qty
      FROM bookings b
      JOIN booking_lines l ON l.booking_id = b.id
      JOIN items i ON i.id = l.item_id
      WHERE b.status NOT IN ('cancelled', 'reversed')) r
JOIN paid_totals pt ON pt.booking_id = r.booking_id
LEFT JOIN transfer_out t ON t.source_booking_line_id = r.booking_line_id;

COMMENT ON VIEW v_customer_line_paid IS
    'نصيب كل سطر من المدفوع الصافي شاملاً التحويلات المدفوعة — 0315.';
