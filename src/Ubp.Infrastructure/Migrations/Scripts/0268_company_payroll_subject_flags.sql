-- 0268 — خضوع الشركة لضريبة المرتبات والتأمينات والتأمين الصحي
-- ---------------------------------------------------------------------------
-- ثلاثة مفاتيح على مستوى الشركة في جدول app_settings (صف واحد):
--   subject_to_payroll_tax      boolean NOT NULL DEFAULT true
--   subject_to_social_insurance boolean NOT NULL DEFAULT true
--   subject_to_health_insurance boolean NOT NULL DEFAULT true
-- الافتراضي "خاضعة" في الثلاثة — السلوك الحالي محفوظ تماماً، ولا يتغير
-- شيء حتى يطفي المستخدم مفتاحاً بنفسه من الإعدادات العامة.
-- عند إطفاء مفتاح: شاشات إعدادات المكوّن تصبح للعرض فقط، والمحرك يحسب
-- المكوّن صفراً حتى مع وجود سياسات مسجلة. الصفوف القائمة كلها خاضعة
-- (DEFAULT true) — لا UPDATE لصف قائم، ولا حذف، ولا بذر.
-- ---------------------------------------------------------------------------

ALTER TABLE app_settings
    ADD COLUMN IF NOT EXISTS subject_to_payroll_tax boolean NOT NULL DEFAULT true,
    ADD COLUMN IF NOT EXISTS subject_to_social_insurance boolean NOT NULL DEFAULT true,
    ADD COLUMN IF NOT EXISTS subject_to_health_insurance boolean NOT NULL DEFAULT true;
