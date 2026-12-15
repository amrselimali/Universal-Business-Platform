-- 0299 — بند المرتبات المستهدف لكل قاعدة عمولة (صنف/تصنيف)
-- ---------------------------------------------------------------------------
-- محرك العمولات كان يصبّ كل المبالغ في بند واحد (إعداد payroll_commission_settings).
-- هنا يصير لكل قاعدة بندها الخاص اختيارياً:
--   * payroll_item_id NULL  = البند العام كما هو اليوم (توافق خلفي كامل).
--   * payroll_item_id محدد  = مبلغ القاعدة يُحقن في بندها ومتغيره.
-- الإجمالي (COMMISSION_TOTAL) يبقى مجموع كل المبالغ، وتصفير متغير مزوّد التنفيذ
-- (zero_when_commission) كما هو. لا تغيير في أي قاعدة حساب أو نسبة أو استثناء.
-- ---------------------------------------------------------------------------

ALTER TABLE payroll_commission_item_rules
    ADD COLUMN IF NOT EXISTS payroll_item_id uuid REFERENCES payroll_items(id) ON DELETE SET NULL;

ALTER TABLE payroll_commission_category_rules
    ADD COLUMN IF NOT EXISTS payroll_item_id uuid REFERENCES payroll_items(id) ON DELETE SET NULL;

COMMENT ON COLUMN payroll_commission_item_rules.payroll_item_id IS
    'بند المرتبات الذي يُحقن فيه مبلغ هذه القاعدة؛ NULL = البند العام في إعدادات المحرك (0299).';
COMMENT ON COLUMN payroll_commission_category_rules.payroll_item_id IS
    'بند المرتبات الذي يُحقن فيه مبلغ قاعدة التصنيف؛ NULL = البند العام في إعدادات المحرك (0299).';
