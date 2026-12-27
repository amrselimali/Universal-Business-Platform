-- 0365 — تسوية رصيد بلصات/كميات بتحويله إلى «دفعة مقدمة غير مخصصة».
-- نوع تسوية ثالث في تسوية العميلة: يتقفل المتبقي وتضاف قيمته لرصيد
-- العميلة في فرع الحجز بلا حركة خزينة وبلا استرداد نقدي. حركة الإيداع
-- مصدرها التسوية نفسها لا سند قبض جديد، فلا تحصيل وهمي في الشفت،
-- واستخدامها لاحقًا يخصم من الرصيد كأي إيداع. التسوية على حساب
-- يختاره صاحب المشروع زيادة تالية مصممة على نفس نوع التسوية.

ALTER TABLE customer_account_settlements
    DROP CONSTRAINT IF EXISTS customer_account_settlements_settlement_type_check;
ALTER TABLE customer_account_settlements
    ADD CONSTRAINT customer_account_settlements_settlement_type_check
    CHECK (settlement_type IN ('refund', 'new_booking', 'unallocated_advance'));

ALTER TABLE customer_unallocated_advance_movements
    ADD COLUMN IF NOT EXISTS settlement_id uuid
        REFERENCES customer_account_settlements(id);
ALTER TABLE customer_unallocated_advance_movements
    DROP CONSTRAINT IF EXISTS customer_unallocated_advance_movements_source_kind_check;
ALTER TABLE customer_unallocated_advance_movements
    ADD CONSTRAINT customer_unallocated_advance_movements_source_kind_check
    CHECK (source_kind IN ('standalone', 'checkout_excess', 'collection_excess',
                           'settlement_conversion', 'allocation', 'refund',
                           'reversal'));
CREATE UNIQUE INDEX IF NOT EXISTS ux_unallocated_advance_active_deposit_settlement
    ON customer_unallocated_advance_movements (settlement_id)
    WHERE status = 'active' AND movement_type = 'deposit'
      AND settlement_id IS NOT NULL;

-- استخدام رصيد مصدره تسوية: التخصيص على الحجز/الفاتورة بلا سند قبض،
-- فيقبل voucher_id فارغًا مع علامة المصدر.
ALTER TABLE booking_payments ALTER COLUMN voucher_id DROP NOT NULL;
ALTER TABLE booking_payments
    DROP CONSTRAINT IF EXISTS ck_booking_payments_allocation_kind;
ALTER TABLE booking_payments
    ADD CONSTRAINT ck_booking_payments_allocation_kind
    CHECK (allocation_kind IS NULL OR allocation_kind IN
           ('external_doctor_advance', 'external_doctor_settlement',
            'settlement_difference', 'unallocated_advance'));
ALTER TABLE document_allocations ALTER COLUMN source_voucher_id DROP NOT NULL;
ALTER TABLE booking_payments DROP CONSTRAINT IF EXISTS ck_booking_payments_source;
ALTER TABLE booking_payments ADD CONSTRAINT ck_booking_payments_source
    CHECK ((voucher_id IS NULL) <> (booking_charge_id IS NULL)
           OR (voucher_id IS NULL AND booking_charge_id IS NULL
               AND allocation_kind = 'unallocated_advance'));
