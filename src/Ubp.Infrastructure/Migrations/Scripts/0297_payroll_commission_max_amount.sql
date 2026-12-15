-- 0297 — حد أقصى اختياري لعمولة العملية الواحدة:
--   في القاعدة العامة (صنف وتبويب) وفي استثناءات الموظفين على الصنف
--   والتبويب أيضاً، وحد الاستثناء يتقدم على حد القاعدة العامة، وغيابه
--   في الحالتين يعني بلا حد أقصى افتراضياً فلا يتغير أي حساب قائم.
--   دفتر العمولة يلتقط الحد المطبق وقيمة العمولة قبل تطبيقه ليبين
--   تفصيل الرقم أن الحد طُبق وقيمته.

ALTER TABLE payroll_commission_item_rules
    ADD COLUMN IF NOT EXISTS max_amount numeric(18,2);
ALTER TABLE payroll_commission_category_rules
    ADD COLUMN IF NOT EXISTS max_amount numeric(18,2);
ALTER TABLE payroll_commission_employee_exceptions
    ADD COLUMN IF NOT EXISTS max_amount numeric(18,2);
ALTER TABLE payroll_commission_employee_category_exceptions
    ADD COLUMN IF NOT EXISTS max_amount numeric(18,2);
ALTER TABLE payroll_commission_entries
    ADD COLUMN IF NOT EXISTS max_amount numeric(18,2);
ALTER TABLE payroll_commission_entries
    ADD COLUMN IF NOT EXISTS uncapped_amount numeric(18,2);

ALTER TABLE payroll_commission_item_rules
    DROP CONSTRAINT IF EXISTS ck_commission_rule_max_amount;
ALTER TABLE payroll_commission_item_rules
    ADD CONSTRAINT ck_commission_rule_max_amount
        CHECK (max_amount IS NULL OR max_amount >= 0);
ALTER TABLE payroll_commission_category_rules
    DROP CONSTRAINT IF EXISTS ck_commission_category_rule_max_amount;
ALTER TABLE payroll_commission_category_rules
    ADD CONSTRAINT ck_commission_category_rule_max_amount
        CHECK (max_amount IS NULL OR max_amount >= 0);
ALTER TABLE payroll_commission_employee_exceptions
    DROP CONSTRAINT IF EXISTS ck_commission_exception_max_amount;
ALTER TABLE payroll_commission_employee_exceptions
    ADD CONSTRAINT ck_commission_exception_max_amount
        CHECK (max_amount IS NULL OR max_amount >= 0);
ALTER TABLE payroll_commission_employee_category_exceptions
    DROP CONSTRAINT IF EXISTS ck_commission_category_exception_max_amount;
ALTER TABLE payroll_commission_employee_category_exceptions
    ADD CONSTRAINT ck_commission_category_exception_max_amount
        CHECK (max_amount IS NULL OR max_amount >= 0);

-- الاستثناء قد يكون حداً أقصى فقط بلا نسبة ولا قيمة وحدة.
ALTER TABLE payroll_commission_employee_exceptions
    DROP CONSTRAINT IF EXISTS ck_commission_exception_value;
ALTER TABLE payroll_commission_employee_exceptions
    ADD CONSTRAINT ck_commission_exception_value
        CHECK (employee_percent IS NOT NULL OR unit_value IS NOT NULL
               OR max_amount IS NOT NULL);
ALTER TABLE payroll_commission_employee_category_exceptions
    DROP CONSTRAINT IF EXISTS ck_commission_category_exception_value;
ALTER TABLE payroll_commission_employee_category_exceptions
    ADD CONSTRAINT ck_commission_category_exception_value
        CHECK (employee_percent IS NOT NULL OR unit_value IS NOT NULL
               OR max_amount IS NOT NULL);

COMMENT ON COLUMN payroll_commission_item_rules.max_amount IS
    'حد أقصى اختياري لعمولة العملية الواحدة؛ فارغ = بلا حد (0297).';
COMMENT ON COLUMN payroll_commission_category_rules.max_amount IS
    'حد أقصى اختياري لعمولة العملية الواحدة؛ فارغ = بلا حد (0297).';
COMMENT ON COLUMN payroll_commission_employee_exceptions.max_amount IS
    'حد أقصى خاص بالموظف يتقدم على حد القاعدة؛ فارغ = حد القاعدة (0297).';
COMMENT ON COLUMN payroll_commission_employee_category_exceptions.max_amount IS
    'حد أقصى خاص بالموظف يتقدم على حد القاعدة؛ فارغ = حد القاعدة (0297).';
COMMENT ON COLUMN payroll_commission_entries.max_amount IS
    'لقطة الحد الأقصى المطبق على عمولة السطر (0297).';
COMMENT ON COLUMN payroll_commission_entries.uncapped_amount IS
    'قيمة عمولة السطر قبل تطبيق الحد الأقصى (0297).';
