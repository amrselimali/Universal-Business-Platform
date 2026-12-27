-- 0366 — تسوية رصيد بلصات/كميات على حساب محاسبي يختاره صاحب المشروع.
-- نوع تسوية رابع في تسوية العميلة: يتقفل المتبقي ويُرحَّل قيد بقيمة
-- التسوية مدينًا مقدمات العميلة ودائنًا الحساب المختار، بلا خزينة
-- وبلا استرداد نقدي، وبصلاحية تسوية العميلة الحالية.

ALTER TABLE customer_account_settlements
    ADD COLUMN IF NOT EXISTS account_id uuid REFERENCES accounts(id) ON DELETE RESTRICT;
ALTER TABLE customer_account_settlements
    DROP CONSTRAINT IF EXISTS customer_account_settlements_settlement_type_check;
ALTER TABLE customer_account_settlements
    ADD CONSTRAINT customer_account_settlements_settlement_type_check
    CHECK (settlement_type IN ('refund', 'new_booking', 'unallocated_advance', 'account'));
ALTER TABLE customer_account_settlements
    DROP CONSTRAINT IF EXISTS ck_customer_account_settlements_account;
ALTER TABLE customer_account_settlements
    ADD CONSTRAINT ck_customer_account_settlements_account
    CHECK ((settlement_type = 'account') = (account_id IS NOT NULL));
CREATE INDEX IF NOT EXISTS ix_customer_account_settlements_account
    ON customer_account_settlements (account_id);
