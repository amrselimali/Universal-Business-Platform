-- 0307 — تحقق مرتبات: تنبيه لو الكمية المنفذة لتصنيف أصناف محدد
-- أكبر من رقم محدد. التصنيف والرقم يُضبطان من شاشة «فحوصات
-- ومخرجات المرتبات» (الرقم في threshold_value والتصنيف في
-- item_category_id)، والقاعدة معطّلة افتراضياً كالبقية فلا يتغير
-- أي سلوك حتى التفعيل وضبط التصنيف والرقم.

ALTER TABLE payroll_check_rules
    ADD COLUMN IF NOT EXISTS item_category_id uuid
        REFERENCES item_categories(id) ON DELETE RESTRICT;
COMMENT ON COLUMN payroll_check_rules.item_category_id IS
    'تصنيف الأصناف المضبوط للفحص من الشاشة — لفاحص الكمية المنفذة (0307).';

INSERT INTO payroll_check_rules
    (check_code, phase, threshold_value, threshold_value2, applies_to) VALUES
    ('executed_quantity_category_over_limit', 'pre_approval', NULL, NULL, 'executors')
ON CONFLICT (check_code) DO NOTHING;
