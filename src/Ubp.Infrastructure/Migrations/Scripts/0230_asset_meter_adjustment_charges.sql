-- 0230 — تسوية العدّاد: تحميل الفرق على موظف/حساب بسعر وحدة + القيد المحاسبي
ALTER TABLE asset_meter_adjustments
    ADD COLUMN IF NOT EXISTS charge_type varchar(10) NOT NULL DEFAULT 'NONE';
ALTER TABLE asset_meter_adjustments DROP CONSTRAINT IF EXISTS ck_asset_meter_adjustment_charge;
ALTER TABLE asset_meter_adjustments ADD CONSTRAINT ck_asset_meter_adjustment_charge
    CHECK (charge_type IN ('NONE', 'EMPLOYEE', 'ACCOUNT'));

ALTER TABLE asset_meter_adjustments ADD COLUMN IF NOT EXISTS employee_id uuid
    REFERENCES employees(id) ON DELETE SET NULL;
ALTER TABLE asset_meter_adjustments ADD COLUMN IF NOT EXISTS account_id uuid
    REFERENCES accounts(id) ON DELETE RESTRICT;
ALTER TABLE asset_meter_adjustments ADD COLUMN IF NOT EXISTS unit_price numeric(18,2) NOT NULL DEFAULT 0;
ALTER TABLE asset_meter_adjustments ADD COLUMN IF NOT EXISTS total_amount numeric(18,2) NOT NULL DEFAULT 0;
ALTER TABLE asset_meter_adjustments ADD COLUMN IF NOT EXISTS journal_entry_id uuid
    REFERENCES journal_entries(id) ON DELETE SET NULL;

CREATE INDEX IF NOT EXISTS ix_asset_meter_adjustments_employee
    ON asset_meter_adjustments (employee_id) WHERE employee_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_asset_meter_adjustments_account
    ON asset_meter_adjustments (account_id) WHERE account_id IS NOT NULL;

-- نوع مصدر جديد لقيود تسويات عدّاد الأجهزة
ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment'));
