-- 0302 — بند مستهدف في استثناء الموظف على التصنيف + علم «تجاهل نسبة ربح الصنف»
-- ---------------------------------------------------------------------------
-- الاتفاق: قاعدة واحدة لكل منتج (نسبة ربح + حد أقصى)، ونسبة الموظف في استثناء
-- على التصنيف، والبند المستهدف يُحدَّد من الاستثناء. وبند «عمولة إيراد» يلزمه
-- تجاهل نسبة ربح الصنف (تُعامَل 100) بينما بند «صافي الربح» يستخدمها كما هي.
--   * payroll_commission_employee_category_exceptions.payroll_item_id
--     NULL = بند القاعدة (أو البند العام عند غيابه) — توافق خلفي كامل.
--   * payroll_items.commission_ignore_profit_percent
--     false افتراضياً = السلوك القائم بلا أي تغيير.
-- لا يمسّ أي حساب قائم: القيمة الافتراضية للعلم false وغياب البند في
-- الاستثناء يرجّع التوجيه لقاعدة الصنف كما كان.
-- ---------------------------------------------------------------------------

ALTER TABLE payroll_commission_employee_category_exceptions
    ADD COLUMN IF NOT EXISTS payroll_item_id uuid
        REFERENCES payroll_items(id) ON DELETE SET NULL;

COMMENT ON COLUMN payroll_commission_employee_category_exceptions.payroll_item_id IS
    'بند المرتبات المستهدف لهذا الموظف على التصنيف؛ NULL = بند القاعدة/البند العام (0302).';

ALTER TABLE payroll_items
    ADD COLUMN IF NOT EXISTS commission_ignore_profit_percent boolean NOT NULL DEFAULT false;

COMMENT ON COLUMN payroll_items.commission_ignore_profit_percent IS
    'بند عمولة يتجاهل نسبة ربح الصنف (تُعامَل 100): تُستخدم لعمولة الإيراد المباشر — 0302.';
