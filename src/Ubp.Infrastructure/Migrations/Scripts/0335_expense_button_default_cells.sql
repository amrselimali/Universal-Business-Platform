-- 0335 — الخلايا الافتراضية غير المعلّمة في أزرار المصروفات المخصصة.
-- الخلية المعلّمة في تعريف الزر تظهر لكل مستخدمي شاشة مصروفات تشغيلية،
-- وغير المعلّمة تتطبق قيمتها الافتراضية في السيرفر ولا تظهر إلا لصاحب
-- صلاحية SHOW_EXPENSE_BUTTON_DEFAULTS على الشاشة نفسها (ومنها آجل على
-- المورد). الصلاحية مسجلة في سجل الشاشات ولا تُمنح لأي دور افتراضياً.
-- هذه الهجرة تضيف حقول القيم الافتراضية لباقي الخلايا فقط.

ALTER TABLE expense_button_definitions
    ADD COLUMN IF NOT EXISTS default_amount numeric(18,4),
    ADD COLUMN IF NOT EXISTS default_quantity numeric(18,4),
    ADD COLUMN IF NOT EXISTS default_unit_price numeric(18,4),
    ADD COLUMN IF NOT EXISTS default_employee_id uuid
        REFERENCES employees(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS default_item_id uuid
        REFERENCES items(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS default_cost_center_id uuid
        REFERENCES cost_centers(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS default_notes varchar(1000);

COMMENT ON COLUMN expense_button_definitions.default_amount IS
    'مبلغ افتراضي لخلية مبلغ غير معلّمة — 0335';
COMMENT ON COLUMN expense_button_definitions.default_on_credit IS
    'آجل على المورد افتراضياً إن لم تعلّم خلية الخزينة/السداد — 0334/0335';
