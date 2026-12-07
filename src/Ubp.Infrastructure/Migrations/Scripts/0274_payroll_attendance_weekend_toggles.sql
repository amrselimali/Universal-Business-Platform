-- 0274 — قاعدة خصم الغياب والإضافي: حضور العطلة كإضافي + معامله + مفتاحا الإضافي والخصم
-- ---------------------------------------------------------------------------
-- (أ) weekend_as_overtime: حضور يوم عطلة نهاية الأسبوع → ساعات إضافي (الافتراضي false،
--     فلا تغيير لسلوك أي دورة قائمة). عند التفعيل: كل ساعات العمل في يوم العطلة تُحتسب
--     إضافياً، ولا يُحتسب فيها غياب، والإضافي المسجَّل في اليوم يُضاف كما هو.
-- (ب) weekend_multiplier_mode: معامل يوم العطلة —
--       double   = 2 (ضعف الأجر الساعي) — الافتراضي،
--       overtime = نفس معامل الإضافي المضبوط في القاعدة (overtime_multiplier)،
--       normal   = نفس حساب الأجر الساعي بلا مضاعفة (1).
-- (ج) overtime_enabled: مفتاح عام — عند الإيقاف «لا يوجد إضافي» إطلاقاً (المبلغ صفر).
-- (د) lateness_deduction_enabled: مفتاح عام — عند الإيقاف «لا يوجد خصم تأخيرات/غياب».
-- كل الأعمدة NOT NULL DEFAULT تحفظ القيم الآمنة القائمة، وبلا أي UPDATE للصف الحالي.
-- ---------------------------------------------------------------------------

ALTER TABLE payroll_attendance_settings
    ADD COLUMN IF NOT EXISTS weekend_as_overtime boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS weekend_multiplier_mode varchar(20) NOT NULL DEFAULT 'double',
    ADD COLUMN IF NOT EXISTS overtime_enabled boolean NOT NULL DEFAULT true,
    ADD COLUMN IF NOT EXISTS lateness_deduction_enabled boolean NOT NULL DEFAULT true;

ALTER TABLE payroll_attendance_settings
    DROP CONSTRAINT IF EXISTS ck_payroll_attendance_weekend_multiplier;

ALTER TABLE payroll_attendance_settings
    ADD CONSTRAINT ck_payroll_attendance_weekend_multiplier
    CHECK (weekend_multiplier_mode IN ('double', 'overtime', 'normal'));

COMMENT ON COLUMN payroll_attendance_settings.weekend_as_overtime IS
    'حضور يوم عطلة نهاية الأسبوع يُحتسب ساعات إضافي (بلا غياب في ذلك اليوم) — 0274.';
COMMENT ON COLUMN payroll_attendance_settings.weekend_multiplier_mode IS
    'معامل يوم العطلة: double = 2، overtime = نفس معامل الإضافي، normal = بلا مضاعفة — 0274.';
COMMENT ON COLUMN payroll_attendance_settings.overtime_enabled IS
    'مفتاح عام: false = لا يوجد إضافي إطلاقاً (المبلغ صفر) — 0274.';
COMMENT ON COLUMN payroll_attendance_settings.lateness_deduction_enabled IS
    'مفتاح عام: false = لا يوجد خصم تأخيرات/غياب إطلاقاً — 0274.';
