-- 0266 — حقولا التنسيب في قاعدة خصم الغياب والإضافي
-- ---------------------------------------------------------------------------
-- الصف الواحد payroll_attendance_settings (0253) يأخذ حقلين جديدين:
--   proration_method text NULL: 'calendar' (أيام تقويمية) أو 'working_days'
--     (أيام عمل) — طريقة تنسيب الشهر الجزئي.
--   weekend_days text NULL: أيام عطلة نهاية الأسبوع بأسماء إنجليزية مفصولة
--     بفاصلة، مثال "Friday,Saturday" — تُستخدم مع طريقة أيام العمل.
-- NULL تعني «غير مضبوط» فيقرأ المحرك افتراضياته الموثقة (تقويمية؛ جمعة/سبت).
-- (إضافة عمودين فقط — لا DELETE ولا UPDATE لصف قائم، ولا بذر.)

ALTER TABLE payroll_attendance_settings
    ADD COLUMN IF NOT EXISTS proration_method text,
    ADD COLUMN IF NOT EXISTS weekend_days text;
