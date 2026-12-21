-- 0333 — إعداد شركة: إظهار خلية «القناة» في شاشة متابعة العملاء
-- الافتراضي FALSE فلا تظهر الخلية عند التحديث حتى يفعّلها يدوياً
-- من إعدادات الشركة، وتحفظ المتابعة بالقيمة الافتراضية «اتصال».
-- قيم القناة المسجلة سلفاً لا تُمس.
ALTER TABLE app_settings
    ADD COLUMN IF NOT EXISTS show_followup_channel boolean NOT NULL DEFAULT FALSE;

COMMENT ON COLUMN app_settings.show_followup_channel IS
    'إظهار خلية القناة في شاشة متابعة العملاء — 0333، الافتراضي غير مفعّل';
