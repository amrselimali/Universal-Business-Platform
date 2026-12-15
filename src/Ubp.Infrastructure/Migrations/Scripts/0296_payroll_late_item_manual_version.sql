-- 0296 — بند خصم التأخير: نسخة «إدخال» زي بند الغياب (بلا شرح معادلة طويل)
-- ---------------------------------------------------------------------------
-- المحرك يكتب أثر كل سطر في payroll_result_details.formula_reference
-- (varchar(100)): كود المعادلة + item:الكود;version:ن + شرح المعادلة
-- (formula:نص المعادلة;vars:القيم). نسخة «المعادلة» لبند التأخير تطوّل هذا
-- النص، فتُحوَّل نسخة البند إلى «إدخال» (manual) مثل بند خصم الغياب القائم:
-- القيمة تُقرأ من متغير LATE_DEDUCTION الذي يحسبه PayrollInputsBuilder بنفس
-- المبلغ، فيبقى النص قصيراً كما كان قبل 0295 بلا أي تغيير في الحساب.
-- صيغة LATE_DEDUCTION_F تبقى في payroll_formulas (غير مستخدمة) فلا يُحذف أثر.
-- لا توسيع لأي عمود ولا مساس بأي بيانات نتائج.
-- ---------------------------------------------------------------------------

UPDATE payroll_item_versions v
SET calculation_type = 'manual',
    formula_code = NULL
FROM payroll_items i
WHERE i.id = v.payroll_item_id
  AND upper(i.code) = 'LATE_DEDUCTION'
  AND upper(v.calculation_type) = 'FORMULA';
