-- 0341 — ترتيب عرض كل أزرار مصروفات تشغيلية بينها: الحالية والمخصصة
-- برقم ترتيب واحد في تعريف كل زر. الافتراضي الترتيب الحالي: الحالية
-- 10..60 والمخصصة القائمة تُزاح +100 فتبقى بعدها بترتيبها النسبي،
-- ولا يتغير شيء في الشاشة عند التحديث.

ALTER TABLE builtin_expense_button_definitions
    ADD COLUMN IF NOT EXISTS sort_order int NOT NULL DEFAULT 0;

UPDATE builtin_expense_button_definitions SET sort_order = CASE button_key
    WHEN 'expense' THEN 10 WHEN 'cash_handover' THEN 20
    WHEN 'employee_advance' THEN 30 WHEN 'item_transfer' THEN 40
    WHEN 'purchase_return' THEN 50 WHEN 'deferred_payment' THEN 60
    ELSE sort_order END
WHERE sort_order = 0;

UPDATE expense_button_definitions SET sort_order = sort_order + 100;
