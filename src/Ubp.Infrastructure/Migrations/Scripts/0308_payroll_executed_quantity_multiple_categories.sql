-- 0308 — توسيع تحقق الكمية المنفذة (0307) لاختيار أكثر من تصنيف
-- أصناف في نفس التحقق: جدول ربط بين قاعدة الفحص والتصنيفات
-- المختارة من الشاشة، وكل تصنيف مختار يُفحص على حدة شاملاً
-- فرعياته. الإعداد القديم بتصنيف واحد في item_category_id يُرحَّل
-- إلى الجدول فيبقى يعمل كما هو، والعمود يبقى متزامناً مع أول
-- تصنيف مختار توافقاً. لا يتغير أي حساب آخر.

CREATE TABLE IF NOT EXISTS payroll_check_rule_item_categories (
    check_code varchar(50) NOT NULL
        REFERENCES payroll_check_rules(check_code) ON DELETE CASCADE,
    item_category_id uuid NOT NULL
        REFERENCES item_categories(id) ON DELETE RESTRICT,
    sort_order integer NOT NULL DEFAULT 0,
    PRIMARY KEY (check_code, item_category_id)
);
COMMENT ON TABLE payroll_check_rule_item_categories IS
    'تصنيفات الأصناف المختارة لقاعدة فحص من الشاشة — لفاحص الكمية المنفذة (0308).';

INSERT INTO payroll_check_rule_item_categories
    (check_code, item_category_id, sort_order)
SELECT check_code, item_category_id, 0
FROM payroll_check_rules
WHERE item_category_id IS NOT NULL
ON CONFLICT DO NOTHING;
