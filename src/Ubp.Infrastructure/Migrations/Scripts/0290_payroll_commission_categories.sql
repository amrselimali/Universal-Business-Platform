-- 0290 — العمولات 2ب: قاعدة عمولة على مستوى التصنيف واستثناء موظف عليه.
-- المحرك (0287) كان يقبل قاعدة واحدة لكل صنف، فكانت العمولة تُضبط صنفاً صنفاً
-- وكل صنف جديد يحتاج قاعدة. هنا يُضاف نطاق أوسع بلا مساس بجداول 0287 ولا
-- بأي صف قائم:
--   payroll_commission_category_rules  قاعدة لكل تصنيف: نفس أعمدة قاعدة
--     الصنف (طريقة الحساب، أساس الكمية، نسبة ربح واحدة للتصنيف، نسبة الموظف
--     العامة، قيمة الوحدة العامة، استبعاد صريح) + effective_from إلزامي فلا
--     تُطبَّق القاعدة على تنفيذ سابق لتاريخ سريانها (منع الإفراج الرجعي)، ولا
--     تشمل التصنيفات الفرعية: مطابقة التصنيف نفسه فقط.
--   payroll_commission_employee_category_exceptions  استثناء موظف على تصنيف
--     كامل: نسبة و/أو قيمة وحدة خاصة تتغلب على القيم العامة (الفراغ يقع على
--     العام)، فريد لكل (موظف، تصنيف).
--   payroll_commission_entries  أعمدة الصورة الجديدة: rule_scope (item/
--     category) و rule_id و category_id، فتاريخ الحساب يبقى مفسَّراً بعد أي
--     تعديل في القواعد. الصفوف القديمة تبقى NULL ومعناها قاعدة صنف.
-- سلم الحسم في الكود: استبعاد يدوي ثم قاعدة الصنف ثم قاعدة التصنيف، والنسب
-- الأخص أولاً: استثناء الموظف على الصنف ثم على التصنيف ثم قيم القاعدة.

CREATE TABLE IF NOT EXISTS payroll_commission_category_rules (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    category_id uuid NOT NULL UNIQUE
        REFERENCES item_categories(id) ON DELETE RESTRICT,
    method varchar(20) NOT NULL DEFAULT 'revenue',
    quantity_basis varchar(20) NOT NULL DEFAULT 'quantity',
    profit_percent numeric(9,4) NOT NULL DEFAULT 100,
    employee_percent numeric(9,4) NOT NULL DEFAULT 0,
    unit_value numeric(18,4) NOT NULL DEFAULT 0,
    is_excluded boolean NOT NULL DEFAULT false,
    is_active boolean NOT NULL DEFAULT true,
    effective_from date NOT NULL,
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid,
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_commission_category_rule_method
        CHECK (method IN ('quantity', 'revenue', 'both')),
    CONSTRAINT ck_commission_category_rule_qty_basis
        CHECK (quantity_basis IN ('quantity', 'meter_units')),
    CONSTRAINT ck_commission_category_rule_percents
        CHECK (profit_percent >= 0 AND employee_percent >= 0 AND unit_value >= 0)
);
COMMENT ON TABLE payroll_commission_category_rules IS
    'قاعدة عمولة على تصنيف كامل: طريقة + نسبة ربح واحدة للتصنيف + نسبة موظف عامة + قيمة وحدة + تاريخ سريان إلزامي (0290).';
COMMENT ON COLUMN payroll_commission_category_rules.effective_from IS
    'أول تاريخ تنفيذ تُطبَّق عليه القاعدة؛ ما قبله يبقى بلا قاعدة فلا تُفرَّج عمولات قديمة رجعياً (0290).';

CREATE TABLE IF NOT EXISTS payroll_commission_employee_category_exceptions (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    employee_id uuid NOT NULL REFERENCES employees(id) ON DELETE RESTRICT,
    category_id uuid NOT NULL REFERENCES item_categories(id) ON DELETE RESTRICT,
    employee_percent numeric(9,4),
    unit_value numeric(18,4),
    is_active boolean NOT NULL DEFAULT true,
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid,
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_commission_category_exception UNIQUE (employee_id, category_id),
    CONSTRAINT ck_commission_category_exception_value
        CHECK (employee_percent IS NOT NULL OR unit_value IS NOT NULL),
    CONSTRAINT ck_commission_category_exception_nonnegative
        CHECK ((employee_percent IS NULL OR employee_percent >= 0)
           AND (unit_value IS NULL OR unit_value >= 0))
);
COMMENT ON TABLE payroll_commission_employee_category_exceptions IS
    'استثناء نسبة/قيمة وحدة لموظف على تصنيف كامل يتغلب على القيم العامة (0290).';

ALTER TABLE payroll_commission_entries
    ADD COLUMN IF NOT EXISTS rule_scope varchar(20);
ALTER TABLE payroll_commission_entries
    ADD COLUMN IF NOT EXISTS rule_id uuid;
ALTER TABLE payroll_commission_entries
    ADD COLUMN IF NOT EXISTS category_id uuid
        REFERENCES item_categories(id) ON DELETE RESTRICT;

ALTER TABLE payroll_commission_entries
    DROP CONSTRAINT IF EXISTS ck_commission_entry_rule_scope;
ALTER TABLE payroll_commission_entries
    ADD CONSTRAINT ck_commission_entry_rule_scope
        CHECK (rule_scope IS NULL OR rule_scope IN ('item', 'category'));
COMMENT ON COLUMN payroll_commission_entries.rule_scope IS
    'نطاق القاعدة التي حسمت السطر: item أو category؛ NULL في الصفوف السابقة لـ0290 ومعناها قاعدة صنف.';
COMMENT ON COLUMN payroll_commission_entries.rule_id IS
    'معرّف القاعدة التي حسمت السطر وقت الحساب (قاعدة صنف أو قاعدة تصنيف).';

CREATE INDEX IF NOT EXISTS ix_commission_entries_category
    ON payroll_commission_entries (category_id) WHERE category_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_items_category
    ON items (category_id) WHERE category_id IS NOT NULL;
