-- 0298 — الحد الأقصى للعمولة نسبة من قيمة إيراد العملية الواحدة:
--   يتحول حد 0297 من مبلغ ثابت إلى نسبة مئوية من إيراد العملية نفسها
--   في القاعدة العامة (صنف وتبويب) وفي استثناءات الموظفين، وحد
--   الاستثناء يتقدم على حد القاعدة، وغيابهما بلا حد أقصى افتراضياً.
--   قيم المبلغ القديمة لا تُرحَّل كنسب حتى لا تُفسَّر خطأ؛ يعاد ضبطها
--   من الشاشة كنسبة. دفتر العمولة يحتفظ بنسبة الحد والحد المحسوب منه.

ALTER TABLE payroll_commission_item_rules
    ADD COLUMN IF NOT EXISTS max_percent_of_revenue numeric(9,4);
ALTER TABLE payroll_commission_category_rules
    ADD COLUMN IF NOT EXISTS max_percent_of_revenue numeric(9,4);
ALTER TABLE payroll_commission_employee_exceptions
    ADD COLUMN IF NOT EXISTS max_percent_of_revenue numeric(9,4);
ALTER TABLE payroll_commission_employee_category_exceptions
    ADD COLUMN IF NOT EXISTS max_percent_of_revenue numeric(9,4);
ALTER TABLE payroll_commission_entries
    ADD COLUMN IF NOT EXISTS max_percent_of_revenue numeric(9,4);

ALTER TABLE payroll_commission_employee_exceptions
    DROP CONSTRAINT IF EXISTS ck_commission_exception_value;
ALTER TABLE payroll_commission_employee_category_exceptions
    DROP CONSTRAINT IF EXISTS ck_commission_category_exception_value;
ALTER TABLE payroll_commission_item_rules
    DROP CONSTRAINT IF EXISTS ck_commission_rule_max_amount;
ALTER TABLE payroll_commission_category_rules
    DROP CONSTRAINT IF EXISTS ck_commission_category_rule_max_amount;
ALTER TABLE payroll_commission_employee_exceptions
    DROP CONSTRAINT IF EXISTS ck_commission_exception_max_amount;
ALTER TABLE payroll_commission_employee_category_exceptions
    DROP CONSTRAINT IF EXISTS ck_commission_category_exception_max_amount;

ALTER TABLE payroll_commission_item_rules
    DROP COLUMN IF EXISTS max_amount;
ALTER TABLE payroll_commission_category_rules
    DROP COLUMN IF EXISTS max_amount;
ALTER TABLE payroll_commission_employee_exceptions
    DROP COLUMN IF EXISTS max_amount;
ALTER TABLE payroll_commission_employee_category_exceptions
    DROP COLUMN IF EXISTS max_amount;

ALTER TABLE payroll_commission_item_rules
    ADD CONSTRAINT ck_commission_rule_max_percent_of_revenue
        CHECK (max_percent_of_revenue IS NULL OR max_percent_of_revenue >= 0);
ALTER TABLE payroll_commission_category_rules
    ADD CONSTRAINT ck_commission_category_rule_max_percent_of_revenue
        CHECK (max_percent_of_revenue IS NULL OR max_percent_of_revenue >= 0);
ALTER TABLE payroll_commission_employee_exceptions
    ADD CONSTRAINT ck_commission_exception_max_percent_of_revenue
        CHECK (max_percent_of_revenue IS NULL OR max_percent_of_revenue >= 0);
ALTER TABLE payroll_commission_employee_category_exceptions
    ADD CONSTRAINT ck_commission_category_exception_max_percent_of_revenue
        CHECK (max_percent_of_revenue IS NULL OR max_percent_of_revenue >= 0);

-- الاستثناء قد يكون حداً أقصى فقط بلا نسبة موظف ولا قيمة وحدة.
ALTER TABLE payroll_commission_employee_exceptions
    ADD CONSTRAINT ck_commission_exception_value
        CHECK (employee_percent IS NOT NULL OR unit_value IS NOT NULL
               OR max_percent_of_revenue IS NOT NULL);
ALTER TABLE payroll_commission_employee_category_exceptions
    ADD CONSTRAINT ck_commission_category_exception_value
        CHECK (employee_percent IS NOT NULL OR unit_value IS NOT NULL
               OR max_percent_of_revenue IS NOT NULL);

COMMENT ON COLUMN payroll_commission_item_rules.max_percent_of_revenue IS
    'حد أقصى اختياري كنسبة من إيراد العملية؛ فارغ = بلا حد (0298).';
COMMENT ON COLUMN payroll_commission_category_rules.max_percent_of_revenue IS
    'حد أقصى اختياري كنسبة من إيراد العملية؛ فارغ = بلا حد (0298).';
COMMENT ON COLUMN payroll_commission_employee_exceptions.max_percent_of_revenue IS
    'حد أقصى خاص كنسبة من الإيراد يتقدم على حد القاعدة؛ فارغ = حد القاعدة (0298).';
COMMENT ON COLUMN payroll_commission_employee_category_exceptions.max_percent_of_revenue IS
    'حد أقصى خاص كنسبة من الإيراد يتقدم على حد القاعدة؛ فارغ = حد القاعدة (0298).';
COMMENT ON COLUMN payroll_commission_entries.max_percent_of_revenue IS
    'لقطة نسبة الحد الأقصى من إيراد السطر (0298).';
COMMENT ON COLUMN payroll_commission_entries.max_amount IS
    'الحد المحسوب من نسبة الحد الأقصى وإيراد السطر (0298).';
