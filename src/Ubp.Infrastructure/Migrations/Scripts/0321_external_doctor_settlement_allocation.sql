-- 0321 — تخصيص دفعة/تسوية الدكتور الخارجي على الحجوزات المنفذة في شفته.
-- الدفعة المقدمة وسند التسوية كانا يسويان حساب الشفت محاسبياً دون سطر
-- booking_payments، فبقي الحجز «غير مسدد» في تحصيلات مستحقة وتقرير الشفت
-- والخدمات المحجوزة. علامة مصدر التخصيص تمنع تكرار سند التسوية عند إعادة
-- فتح الشفت وإعادة إغلاقه، ولقطة رصيد الإصلاح جيل جديد بلا حذف القديم.
ALTER TABLE booking_payments
    ADD COLUMN IF NOT EXISTS source_shift_id uuid
        REFERENCES cashier_shifts(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS allocation_kind varchar(40);

ALTER TABLE booking_payments
    DROP CONSTRAINT IF EXISTS ck_booking_payments_allocation_kind;
ALTER TABLE booking_payments
    ADD CONSTRAINT ck_booking_payments_allocation_kind
    CHECK (allocation_kind IS NULL OR allocation_kind IN
           ('external_doctor_advance', 'external_doctor_settlement'));

CREATE UNIQUE INDEX IF NOT EXISTS ux_booking_payments_doctor_settlement
    ON booking_payments (source_shift_id, booking_id)
    WHERE allocation_kind = 'external_doctor_settlement'
      AND source_shift_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_booking_payments_source_shift
    ON booking_payments (source_shift_id)
    WHERE source_shift_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_vouchers_doctor_advance_shift
    ON vouchers (shift_id, receipt_type)
    WHERE receipt_type = 'ADVANCE';

COMMENT ON COLUMN booking_payments.source_shift_id IS
    'شفت الدكتور الخارجي مصدر تخصيص الدفعة/التسوية — 0321';
COMMENT ON COLUMN booking_payments.allocation_kind IS
    'external_doctor_advance/external_doctor_settlement لمنع تكرار التخصيص — 0321';

ALTER TABLE shift_customer_balance_snapshots
    DROP CONSTRAINT IF EXISTS shift_customer_balance_snapshots_source_check;
ALTER TABLE shift_customer_balance_snapshots
    ADD CONSTRAINT shift_customer_balance_snapshots_source_check
    CHECK (source IN ('close', 'legacy_first_open', 'repair'));
