-- 0344: خلايا شاشة إضافة عميل القابلة للإظهار/الإخفاء من الإعدادات.
-- تُحفظ المخفية فقط؛ الفارغ يعني كل الخلايا الحالية ظاهرة كما كانت.
ALTER TABLE app_settings
    ADD COLUMN IF NOT EXISTS customer_dialog_hidden_fields text NOT NULL DEFAULT '';

COMMENT ON COLUMN app_settings.customer_dialog_hidden_fields IS
    'Comma-separated hidden customer add-dialog field keys; empty shows all fields.';
