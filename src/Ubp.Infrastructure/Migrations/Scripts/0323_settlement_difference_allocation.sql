-- 0323 — تخصيص فرق تسوية شراء خدمة أخرى على الحجز الجديد.
-- الفرق المحصّل كان يظهر في الشفت والخزينة دون booking_payments على الحجز
-- الجديد، فبقي مستحقاً في الخدمات المحجوزة. علامة مصدر التسوية تمنع تكرار
-- التخصيص عند إعادة تطبيق إصلاح الحالات القديمة.
ALTER TABLE booking_payments
    ADD COLUMN IF NOT EXISTS source_settlement_id uuid
        REFERENCES customer_account_settlements(id) ON DELETE SET NULL;

ALTER TABLE booking_payments
    DROP CONSTRAINT IF EXISTS ck_booking_payments_allocation_kind;
ALTER TABLE booking_payments
    ADD CONSTRAINT ck_booking_payments_allocation_kind
    CHECK (allocation_kind IS NULL OR allocation_kind IN
           ('external_doctor_advance', 'external_doctor_settlement',
            'settlement_difference'));

CREATE UNIQUE INDEX IF NOT EXISTS ux_booking_payments_settlement_difference
    ON booking_payments (source_settlement_id)
    WHERE allocation_kind = 'settlement_difference'
      AND source_settlement_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_booking_payments_source_settlement
    ON booking_payments (source_settlement_id)
    WHERE source_settlement_id IS NOT NULL;

COMMENT ON COLUMN booking_payments.source_settlement_id IS
    'تسوية حساب العميل مصدر تخصيص فرق شراء خدمة أخرى — 0323';
