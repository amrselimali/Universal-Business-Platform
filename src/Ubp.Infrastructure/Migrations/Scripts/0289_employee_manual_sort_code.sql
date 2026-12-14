-- 0289 — كود يدوي لترتيب الموظفين في الكشوف: رقم صحيح اختياري يُدخله
-- المستخدم في ملف الموظف، وتظهر كشوف المرتبات مرتبة به تصاعدياً،
-- ومن بلا كود يدوي يظهر بعد المرقّمين بترتيب الكود الحالي.
-- لا قيد تفرد: تكرار نفس الرقم لموظفين مسموح، والترتيب الثانوي عند
-- التساوي بالكود الحالي. الكود الحالي للموظف وتفرده لا يتغيران.

ALTER TABLE employees ADD COLUMN IF NOT EXISTS manual_sort_code integer;

COMMENT ON COLUMN employees.manual_sort_code IS
    'كود يدوي اختياري لترتيب الموظف في الكشوف (0289): تصاعدي، والفارغ أخيراً، والتكرار مسموح بترتيب ثانوي بالكود.';

CREATE INDEX IF NOT EXISTS ix_employees_manual_sort_code
    ON employees (manual_sort_code, code);
