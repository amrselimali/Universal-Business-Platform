-- 0300 — بند المرتبات المستهدف على سطر دفتر العمولة
-- تفصيل كل عمود عمولة يفلتر بعملياته فقط، فلا بد أن يحمل سطر الدفتر
-- البند الذي صبّ فيه مبلغه وقت الحساب. NULL = البند العام في الإعدادات.
ALTER TABLE payroll_commission_entries
    ADD COLUMN IF NOT EXISTS payroll_item_id uuid
        REFERENCES payroll_items(id) ON DELETE SET NULL;
-- تعبئة رجعية من قاعدة السطر المحفوظة (0290/0299) حيث أمكن.
UPDATE payroll_commission_entries e
SET payroll_item_id = r.payroll_item_id
FROM payroll_commission_item_rules r
WHERE e.payroll_item_id IS NULL AND e.rule_scope = 'item' AND e.rule_id = r.id;
UPDATE payroll_commission_entries e
SET payroll_item_id = r.payroll_item_id
FROM payroll_commission_category_rules r
WHERE e.payroll_item_id IS NULL AND e.rule_scope = 'category' AND e.rule_id = r.id;
CREATE INDEX IF NOT EXISTS ix_commission_entries_payroll_item
    ON payroll_commission_entries (payroll_item_id) WHERE payroll_item_id IS NOT NULL;
COMMENT ON COLUMN payroll_commission_entries.payroll_item_id IS
    'بند المرتبات الذي صبّ فيه مبلغ السطر وقت الحساب؛ NULL = البند العام (0300).';
