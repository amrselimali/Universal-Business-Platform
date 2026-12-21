-- 0336 — اسم عرض مخصص لكل خلية في تعريف زر المصروف المخصص.
-- يظهر عنواناً للخلية في سطر تسجيل ذلك الزر فقط، ولا يغير معنى الخلية
-- أو حسابها أو إلزامها أو اسمها في أي شاشة أو تقرير آخر. فارغ يعني
-- الاسم الأصلي المترجم.

ALTER TABLE expense_button_definitions
    ADD COLUMN IF NOT EXISTS label_date varchar(100),
    ADD COLUMN IF NOT EXISTS label_description varchar(100),
    ADD COLUMN IF NOT EXISTS label_amount varchar(100),
    ADD COLUMN IF NOT EXISTS label_treasury varchar(100),
    ADD COLUMN IF NOT EXISTS label_supplier varchar(100),
    ADD COLUMN IF NOT EXISTS label_employee varchar(100),
    ADD COLUMN IF NOT EXISTS label_item varchar(100),
    ADD COLUMN IF NOT EXISTS label_quantity varchar(100),
    ADD COLUMN IF NOT EXISTS label_unit_price varchar(100),
    ADD COLUMN IF NOT EXISTS label_cost_center varchar(100),
    ADD COLUMN IF NOT EXISTS label_notes varchar(100),
    ADD COLUMN IF NOT EXISTS label_branch varchar(100);

COMMENT ON COLUMN expense_button_definitions.label_quantity IS
    'اسم عرض خلية الكمية في سطر تسجيل الزر فقط — 0336';
