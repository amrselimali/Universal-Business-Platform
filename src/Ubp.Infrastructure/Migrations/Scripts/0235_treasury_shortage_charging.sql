-- 0235 — تحميل عجز الخزينة على حساب سلف العاملين (افتراضي) أو حساب مختار من الشجرة
ALTER TABLE treasuries ADD COLUMN IF NOT EXISTS over_short_use_advances_account boolean
    NOT NULL DEFAULT true;

COMMENT ON COLUMN treasuries.over_short_use_advances_account IS
    'عجز الشفت يُحمَّل على حساب سلف العاملين من إعدادات الحسابات (true، افتراضي) أو على over_short_account_id (false) — 0235.';
