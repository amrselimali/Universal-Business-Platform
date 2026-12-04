-- 0243 — أوبشن شاشة الخزينة: العجز يُحمَّل على حساب الجزاءات أو على حساب آخر
--        (خطة الإصلاح 1، البند 12.3)
-- ---------------------------------------------------------------------------
-- عمودان جديدان على treasuries (لا إعادة استخدام over_short_account_id — لأن
-- الـ mapping في ListLinkedPostingsAsync يقرأه ويُظهره في «التسجيلات المربوطة»،
-- فلو خُزّن الحساب الآخر فيه لظهر في التبويب مناقضاً لـ «قيد فقط»).
-- وعمود over_short_use_advances_account القديم يبقى في قاعدة البيانات (لا DROP).
-- Backfill: الخزائن التي كان سويتش السلف فيها مغلقاً ولها حساب عجز معيّن
-- (over_short_use_advances_account = false AND over_short_account_id IS NOT NULL)
-- → mode = 'account' + shortage_other_account_id = over_short_account_id
-- (حفظاً لاختيار صريح قائم)؛ وكل ما عداها → mode = 'penalty' (الافتراضي الجديد).
ALTER TABLE treasuries ADD COLUMN IF NOT EXISTS shortage_charge_mode varchar(12)
    NOT NULL DEFAULT 'penalty';
ALTER TABLE treasuries DROP CONSTRAINT IF EXISTS ck_treasuries_shortage_charge_mode;
ALTER TABLE treasuries ADD CONSTRAINT ck_treasuries_shortage_charge_mode
    CHECK (shortage_charge_mode IN ('penalty', 'account'));

ALTER TABLE treasuries ADD COLUMN IF NOT EXISTS shortage_other_account_id uuid
    REFERENCES accounts(id) ON DELETE SET NULL;

UPDATE treasuries
SET shortage_charge_mode = 'account',
    shortage_other_account_id = over_short_account_id
WHERE over_short_use_advances_account = false
  AND over_short_account_id IS NOT NULL;

COMMENT ON COLUMN treasuries.shortage_charge_mode IS
    'العجز يُحمَّل على مين: penalty = حساب الجزاءات الافتراضي (يدخل دورة الجزاءات وتسويتها)، account = حساب آخر من شجرة الحسابات (قيد محاسبي فقط) — 0243.';
COMMENT ON COLUMN treasuries.shortage_other_account_id IS
    'الحساب الآخر الذي يُحمَّل عليه العجز عند اختيار shortage_charge_mode = account — 0243.';
