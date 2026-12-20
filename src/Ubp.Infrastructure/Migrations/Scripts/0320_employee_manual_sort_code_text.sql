-- 0320 — الكود اليدوي لترتيب الموظف في الكشوف (0289) يصبح نصياً:
-- يقبل حروفاً وأرقاماً مثل E16 بدل الأرقام فقط. القيم الرقمية الحالية
-- تتحول إلى نصوص كما هي (16 تبقى '16')، والفارغ يبقى فارغاً ويظهر
-- بعد المرقّمين، والتكرار مسموح كما كان. الترتيب «طبيعي»: مقاطع
-- الأرقام بقيمتها العددية (2 قبل 10، وE9 قبل E16) عبر دالة
-- ubp_natural_sort_key، ويطابقها NaturalStringComparer في الكود.

-- مفتاح ترتيب طبيعي: كل مقطع أرقام يُبطَّن بأصفار بادئة لعرض ثابت
-- (50 = أقصى طول للعمود) فيُقارن عددياً، والحروف بحالة موحّدة.
CREATE OR REPLACE FUNCTION ubp_natural_sort_key(code text)
RETURNS text
LANGUAGE plpgsql
IMMUTABLE
AS $$
DECLARE
    result text := '';
    i integer := 1;
    run_start integer;
    ch text;
BEGIN
    IF code IS NULL OR btrim(code) = '' THEN
        RETURN NULL;
    END IF;
    code := btrim(code);
    WHILE i <= length(code) LOOP
        ch := substr(code, i, 1);
        IF ch ~ '[0-9]' THEN
            run_start := i;
            WHILE i <= length(code) AND substr(code, i, 1) ~ '[0-9]' LOOP
                i := i + 1;
            END LOOP;
            result := result || lpad(substr(code, run_start, i - run_start), 50, '0');
        ELSE
            result := result || upper(ch);
            i := i + 1;
        END IF;
    END LOOP;
    RETURN result;
END;
$$;

ALTER TABLE employees
    ALTER COLUMN manual_sort_code TYPE varchar(50)
    USING manual_sort_code::text;

COMMENT ON COLUMN employees.manual_sort_code IS
    'كود يدوي اختياري لترتيب الموظف في الكشوف (0289/0320): نصي يقبل حروفاً وأرقاماً مثل E16، ترتيب طبيعي تصاعدي، والفارغ أخيراً، والتكرار مسموح بترتيب ثانوي بالكود.';

DROP INDEX IF EXISTS ix_employees_manual_sort_code;
CREATE INDEX IF NOT EXISTS ix_employees_manual_sort_code
    ON employees (ubp_natural_sort_key(manual_sort_code), code);
