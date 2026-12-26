-- 0358 — دفعة مقدمة غير مخصصة لكل عميل وفرع لوحده (الزيادة الأولى: الأساس والإيداع)
-- دفتر حركات صريح يوسم الجزء غير المخصص من سند القبض، فلا يختلط
-- بسندات القبض العامة ولا يُستخدم مرتين عند تنفيذ الاستخدام لاحقًا.
-- الرصيد = مجموع الحركات النشطة المرتبطة بسند مسودة/مرحّل غير معكوس
-- لنفس العميل والفرع. أنواع الحركات اللاحقة (تخصيص/استرداد) محجوزة
-- في القيد من الآن حتى لا تتغير بنية الدفتر عند تنفيذها.

ALTER TABLE vouchers ALTER COLUMN receipt_type TYPE varchar(30);
ALTER TABLE vouchers DROP CONSTRAINT IF EXISTS ck_vouchers_receipt_type;
ALTER TABLE vouchers ADD CONSTRAINT ck_vouchers_receipt_type
    CHECK (receipt_type IN ('ORIGINAL', 'REVERSAL', 'ADJUSTED', 'ADVANCE',
                            'UNALLOCATED_ADVANCE'));

CREATE TABLE IF NOT EXISTS customer_unallocated_advance_movements (
    id uuid PRIMARY KEY,
    branch_id uuid NOT NULL REFERENCES branches(id),
    customer_id uuid NOT NULL REFERENCES customers(id),
    voucher_id uuid REFERENCES vouchers(id) ON DELETE SET NULL,
    booking_id uuid REFERENCES bookings(id),
    source_movement_id uuid REFERENCES customer_unallocated_advance_movements(id),
    movement_type varchar(20) NOT NULL
        CHECK (movement_type IN ('deposit', 'allocation', 'refund', 'reversal')),
    source_kind varchar(30) NOT NULL
        CHECK (source_kind IN ('standalone', 'checkout_excess', 'collection_excess',
                               'allocation', 'refund', 'reversal')),
    amount numeric(18,2) NOT NULL CHECK (amount <> 0),
    status varchar(20) NOT NULL DEFAULT 'active'
        CHECK (status IN ('active', 'reversed')),
    notes text,
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    reversed_at timestamptz
);

-- إيداع نشط واحد لكل سند: يمنع تسجيل نفس الزيادة مرتين على السند نفسه.
CREATE UNIQUE INDEX IF NOT EXISTS ux_unallocated_advance_active_deposit_voucher
    ON customer_unallocated_advance_movements (voucher_id)
    WHERE status = 'active' AND movement_type = 'deposit' AND voucher_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_unallocated_advance_customer_branch
    ON customer_unallocated_advance_movements (customer_id, branch_id, status, created_at);

COMMENT ON TABLE customer_unallocated_advance_movements IS
    'دفتر حركات دفعة مقدمة غير مخصصة لكل عميل وفرع لوحده — 0358';
