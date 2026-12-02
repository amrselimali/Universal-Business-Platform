-- 0236 — بنود المرتب: طبيعة البند (إضافة/خصم) + الحساب المربوط + ربط تسويات «ضمن المرتب» بالبند
ALTER TABLE payroll_items ADD COLUMN IF NOT EXISTS nature varchar(10) NOT NULL DEFAULT 'addition';
ALTER TABLE payroll_items DROP CONSTRAINT IF EXISTS ck_payroll_items_nature;
ALTER TABLE payroll_items ADD CONSTRAINT ck_payroll_items_nature
    CHECK (nature IN ('addition', 'deduction'));
ALTER TABLE payroll_items ADD COLUMN IF NOT EXISTS account_id uuid
    REFERENCES accounts(id) ON DELETE RESTRICT;

ALTER TABLE employee_advance_settlements ADD COLUMN IF NOT EXISTS payroll_item_id uuid
    REFERENCES payroll_items(id) ON DELETE SET NULL;
