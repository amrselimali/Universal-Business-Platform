-- 0379 — «تحويل لفرع آخر» في تسوية العميلة على الحساب الجاري بين
-- الفرعين بدل الخزينة: تُقفل كمية التسوية في فرع المصدر ويُنشأ حجز
-- بنفس الخدمة والكمية والسعر للعميلة الجديدة في الفرع الهدف، وينتقل
-- معه المستحق والدفعة المقدمة غير المخصصة، بقيدين مرحّلين على جاري
-- الفرعين وسطر سالب في شفت المصدر وموجب في شفت الهدف بلا نقدية.
-- كشف حساب الجاري بين فرعين زيادة تالية على قيود الجاري ومستندات
-- التحويل هذه. التسويات القائمة بلا هدف ولا يتغير أي سجل قائم.

ALTER TABLE customer_account_settlements
    ADD COLUMN IF NOT EXISTS target_branch_id uuid
        REFERENCES branches(id) ON DELETE RESTRICT,
    ADD COLUMN IF NOT EXISTS target_customer_id uuid
        REFERENCES customers(id) ON DELETE RESTRICT,
    ADD COLUMN IF NOT EXISTS target_journal_entry_id uuid
        REFERENCES journal_entries(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS transfer_advance_amount numeric(18,2)
        NOT NULL DEFAULT 0 CHECK (transfer_advance_amount >= 0);

ALTER TABLE customer_account_settlements
    DROP CONSTRAINT IF EXISTS customer_account_settlements_settlement_type_check;
ALTER TABLE customer_account_settlements
    ADD CONSTRAINT customer_account_settlements_settlement_type_check
    CHECK (settlement_type IN ('refund', 'new_booking', 'unallocated_advance',
                               'account', 'branch_transfer'));

-- قيمة التحويل قد تكون سالبة حين يزيد المستحق المنقول على المدفوع،
-- فالسالب مسموح لنوع التحويل وحده وباقي الأنواع كما كانت.
ALTER TABLE customer_account_settlements
    DROP CONSTRAINT IF EXISTS customer_account_settlements_total_refund_check;
ALTER TABLE customer_account_settlements
    ADD CONSTRAINT ck_customer_account_settlements_total_refund
    CHECK (settlement_type = 'branch_transfer' OR total_refund >= 0);

ALTER TABLE customer_account_settlements
    DROP CONSTRAINT IF EXISTS ck_customer_account_settlements_branch_transfer;
ALTER TABLE customer_account_settlements
    ADD CONSTRAINT ck_customer_account_settlements_branch_transfer
    CHECK ((settlement_type = 'branch_transfer')
           = (target_branch_id IS NOT NULL AND target_customer_id IS NOT NULL)
           AND (target_branch_id IS NULL OR target_branch_id <> branch_id));

CREATE INDEX IF NOT EXISTS ix_customer_account_settlements_target_branch
    ON customer_account_settlements (target_branch_id, target_customer_id);

-- حركات الدفعة المقدمة المنقولة بين فرعين: سالبة في المصدر وموجبة
-- في الهدف بمصدرها التسوية نفسها، بلا سند قبض ولا حركة خزينة.
ALTER TABLE customer_unallocated_advance_movements
    DROP CONSTRAINT IF EXISTS customer_unallocated_advance_movements_movement_type_check;
ALTER TABLE customer_unallocated_advance_movements
    ADD CONSTRAINT customer_unallocated_advance_movements_movement_type_check
    CHECK (movement_type IN ('deposit', 'allocation', 'refund', 'reversal',
                             'branch_transfer'));
ALTER TABLE customer_unallocated_advance_movements
    DROP CONSTRAINT IF EXISTS customer_unallocated_advance_movements_source_kind_check;
ALTER TABLE customer_unallocated_advance_movements
    ADD CONSTRAINT customer_unallocated_advance_movements_source_kind_check
    CHECK (source_kind IN ('standalone', 'checkout_excess', 'collection_excess',
                           'settlement_conversion', 'allocation', 'refund',
                           'reversal', 'branch_transfer'));
