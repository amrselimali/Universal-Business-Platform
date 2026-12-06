-- 0271 — قاعدة الغياب لليوم بلا صف حضور (يدوية من سياسة بند خصم الغياب)
-- ---------------------------------------------------------------------------
-- أربعة مفاتيح على payroll_item_policies، كلها false افتراضياً فلا يتغير
-- سلوك أي دورة قائمة حتى يفعّلها المستخدم من شاشة سياسات بنود المرتبات:
-- missing_day_as_absence: يوم عمل بلا صف attendance_daily يُحسب غياباً؛
-- only_time_managed: القاعدة تطبق فقط على الخاضعين لإدارة الوقت؛
-- exclude_weekends: عطلات نهاية الأسبوع (حسب سياسة الغياب) لا تُحسب غياباً؛
-- exclude_approved_leaves: أيام الإجازات المعتمدة لا تُحسب غياباً.
-- بلا حذف لأي بيانات؛ والسياسات المزروعة في 0270 تبقى كل مفاتيحها false.
-- ---------------------------------------------------------------------------

ALTER TABLE payroll_item_policies
    ADD COLUMN IF NOT EXISTS missing_day_as_absence boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS only_time_managed boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS exclude_weekends boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS exclude_approved_leaves boolean NOT NULL DEFAULT false;
