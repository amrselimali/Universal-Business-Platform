-- 0326 — حجب موظفي الإدارة العليا إلا بصلاحية مستقلة
-- «عرض موظفي الإدارة العليا» (VIEW_SENIOR_MANAGEMENT) على شاشة الموظفون.
-- الافتراضي غير محجوب لكل الحاليين والجدد، فلا يختفي أحد عند التحديث؛
-- الحجب يبدأ فقط بتعليم الموظف من ملفه ممن له الصلاحية.
ALTER TABLE employees
    ADD COLUMN IF NOT EXISTS is_senior_management boolean NOT NULL DEFAULT false;

CREATE INDEX IF NOT EXISTS ix_employees_senior_management
    ON employees (is_senior_management) WHERE is_senior_management;

COMMENT ON COLUMN employees.is_senior_management IS
    'موظف إدارة عليا محجوب إلا بصلاحية VIEW_SENIOR_MANAGEMENT — 0326';
