-- 0328 — كود الموظف الآلي على مستوى الشركة كلها لا لكل فرع
-- كان فريداً داخل الفرع فقط (0094) فتكرر الرقم نفسه بين الفروع
-- واصطدم التعديل عند تغيير الفرع. الآن الترقيم ومنع التكرار على
-- مستوى الشركة: المكررات القائمة عبر الفروع تُعاد ترقيمها بأرقام
-- جديدة بعد أكبر رقم مستخدم، والأقدم يحتفظ برقمه.
DO $$
DECLARE
    dup RECORD;
    next_code bigint;
BEGIN
    SELECT COALESCE(MAX(NULLIF(regexp_replace(code, '[^0-9]', '', 'g'), '')::bigint), 0)
      INTO next_code FROM employees;
    FOR dup IN
        SELECT id FROM (
            SELECT id, ROW_NUMBER() OVER (
                       PARTITION BY code ORDER BY created_at, id) AS rn
            FROM employees
        ) ranked WHERE rn > 1 ORDER BY id
    LOOP
        next_code := next_code + 1;
        UPDATE employees SET code = next_code::text WHERE id = dup.id;
    END LOOP;
END $$;

DROP INDEX IF EXISTS ux_employees_branch_code;
CREATE UNIQUE INDEX IF NOT EXISTS ux_employees_code ON employees (code);

COMMENT ON INDEX ux_employees_code IS
    'كود الموظف الآلي فريد على مستوى الشركة كلها عبر كل الفروع — 0328';
