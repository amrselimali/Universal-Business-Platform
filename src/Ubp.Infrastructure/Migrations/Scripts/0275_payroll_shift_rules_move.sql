-- 0275 — كل قواعد حساب التأخير/الإضافي في الوردية + ساعات العطلة على اليومية
-- ---------------------------------------------------------------------------
-- (أ) انتقال القواعد من «قاعدة خصم الغياب والإضافي» إلى «الورديات وقواعدها»:
--     attendance_shifts يأخذ أربعة أعمدة (بنفس معاني 0274):
--       weekend_as_overtime        حضور العطلة → ساعات إضافي (بلا غياب في اليوم)
--       weekend_multiplier_mode    double (2) | overtime (نفس معامل الإضافي) | normal (بلا مضاعفة)
--       overtime_enabled           false = لا يوجد إضافي لهذه الوردية
--       lateness_deduction_enabled false = لا يوجد خصم تأخيرات لهذه الوردية
--     وحقول 0274 المكررة تُزال من payroll_attendance_settings (القاعدة تبقى لأسعار
--     الساعة/التنسيب/أيام العطلة فقط).
-- (ب) attendance_daily يأخذ لقطة ساعات العطلة ومعاملها لحظة تطبيق قواعد الوردية:
--       weekend_overtime_hours      ساعات حضور يوم العطلة المحتسبة إضافياً
--       weekend_overtime_multiplier المعامل المطبَّق (2/معامل الإضافي/1) وقت التطبيق
--     فلا يحتاج حساب الأجر لمعرفة الوردية، ويبقى الأثر قابلاً للتتبع.
-- القيم الافتراضية آمنة للصفوف القائمة (لا عطلة إضافية، الإضافي والخصم مفعّلان،
-- ساعات عطلة صفر) — بلا أي UPDATE جماعي.
-- ---------------------------------------------------------------------------

ALTER TABLE attendance_shifts
    ADD COLUMN IF NOT EXISTS weekend_as_overtime boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS weekend_multiplier_mode varchar(20) NOT NULL DEFAULT 'double',
    ADD COLUMN IF NOT EXISTS overtime_enabled boolean NOT NULL DEFAULT true,
    ADD COLUMN IF NOT EXISTS lateness_deduction_enabled boolean NOT NULL DEFAULT true;

ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_weekend_multiplier;
ALTER TABLE attendance_shifts
    ADD CONSTRAINT ck_attendance_shift_weekend_multiplier
    CHECK (weekend_multiplier_mode IN ('double', 'overtime', 'normal'));

ALTER TABLE attendance_daily
    ADD COLUMN IF NOT EXISTS weekend_overtime_hours numeric(8,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS weekend_overtime_multiplier numeric(5,2) NOT NULL DEFAULT 1;

COMMENT ON COLUMN attendance_shifts.weekend_as_overtime IS
    'حضور يوم عطلة نهاية الأسبوع يُحتسب ساعات إضافي (بلا غياب) — 0275.';
COMMENT ON COLUMN attendance_shifts.weekend_multiplier_mode IS
    'معامل يوم العطلة: double = 2، overtime = نفس معامل الإضافي، normal = بلا مضاعفة — 0275.';
COMMENT ON COLUMN attendance_shifts.overtime_enabled IS
    'مفتاح الوردية: false = لا يوجد إضافي لهذه الوردية — 0275.';
COMMENT ON COLUMN attendance_shifts.lateness_deduction_enabled IS
    'مفتاح الوردية: false = لا يوجد خصم تأخيرات لهذه الوردية — 0275.';
COMMENT ON COLUMN attendance_daily.weekend_overtime_hours IS
    'ساعات حضور يوم العطلة المحتسبة إضافياً (لقطة وقت تطبيق قواعد الوردية) — 0275.';
COMMENT ON COLUMN attendance_daily.weekend_overtime_multiplier IS
    'معامل ساعات العطلة المطبَّق وقت التطبيق (2/معامل الإضافي/1) — 0275.';

-- إزالة القواعد المكررة من قاعدة خصم الغياب والإضافي (انتقلت إلى الوردية).
ALTER TABLE payroll_attendance_settings DROP CONSTRAINT IF EXISTS ck_payroll_attendance_weekend_multiplier;
ALTER TABLE payroll_attendance_settings
    DROP COLUMN IF EXISTS weekend_as_overtime,
    DROP COLUMN IF EXISTS weekend_multiplier_mode,
    DROP COLUMN IF EXISTS overtime_enabled,
    DROP COLUMN IF EXISTS lateness_deduction_enabled;
