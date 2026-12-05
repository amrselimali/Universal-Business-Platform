-- 0255 — مزامنة أجهزة الحضور/البصمة عبر الإنترنت + ملفات تعريف استيراد Excel/CSV
-- ---------------------------------------------------------------------------
-- (1) attendance_device_sync_settings — إعدادات سحب واحدة لكل جهاز (صف واحد
--     لكل جهاز): الرابط + نوع الاعتماد والسر + مفتاح المحول + الفترة بالدقائق
--     + مفعّل/موقوف + نتيجة آخر مزامنة. جدول مستقل (لا أعمدة على
--     attendance_devices) حتى تبقى نواة 0252 كما هي، وحتى تُدار الإعدادات كلها
--     من شاشة الأجهزة لا من الكود.
--     * الاعتماد الصادر يُخزَّن كما هو (نصاً) على سابقة توكن واتساب
--       (branch_whatsapp_settings.access_token): سرٌّ يجب إرساله كما هو عند
--       كل سحب، فتجزئته أحادية الاتجاه (SHA-256) تجعله غير قابل للاستخدام.
--     * لا أسماء بائعين ولا روابط افتراضية في الكود — الرابط وكل شيء من الواجهة.
--     * فرض "إنترنت فقط" ليس قيد قاعدة بيانات بل تحقق في الخدمة عند الحفظ
--       وقبل كل سحب (يرفض أي رابط يشير لعنوان خاص/محلي RFC1918/localhost).
-- (2) attendance_import_profiles — ملف تعريف ربط أعمدة محفوظ لكل جهاز:
--     mapping jsonb يربط كل حقل موحد (device_employee_code/event_time/
--     direction/device_record_no) باسم عمود في الملف؛ ملف واحد افتراضي لكل جهاز.
-- (3) attendance_sync_runs — سجل كل عملية مزامنة (مجدولة/يدوية): الحالة
--     والعدد المقبول/المرفوض والرسالة — ليراها المستخدم من الشاشة.
-- بلا أي DELETE في هذا الملف؛ ولا تعديل على جداول 0252.
CREATE TABLE IF NOT EXISTS attendance_device_sync_settings (
    id               uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    device_id        uuid NOT NULL REFERENCES attendance_devices(id) ON DELETE CASCADE,
    sync_url         text NOT NULL,
    auth_kind        varchar(20) NOT NULL DEFAULT 'none'
                     CHECK (auth_kind IN ('none', 'bearer', 'basic', 'header')),
    auth_secret      text,
    auth_header_name varchar(100),
    adapter_key      varchar(100) NOT NULL DEFAULT 'generic-http-json',
    interval_minutes int NOT NULL DEFAULT 60 CHECK (interval_minutes BETWEEN 5 AND 1440),
    is_enabled       boolean NOT NULL DEFAULT false,
    last_sync_at     timestamptz,
    last_sync_status varchar(20) CHECK (last_sync_status IS NULL OR last_sync_status IN ('ok', 'failed', 'disabled')),
    last_sync_message text,
    last_sync_accepted int NOT NULL DEFAULT 0,
    last_sync_rejected int NOT NULL DEFAULT 0,
    updated_by       uuid REFERENCES users(id) ON DELETE SET NULL,
    updated_at       timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_attendance_device_sync_settings_device UNIQUE (device_id)
);

CREATE TABLE IF NOT EXISTS attendance_import_profiles (
    id         uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    device_id  uuid NOT NULL REFERENCES attendance_devices(id) ON DELETE CASCADE,
    name       varchar(100) NOT NULL DEFAULT 'افتراضي',
    mapping    jsonb NOT NULL DEFAULT '{}'::jsonb,
    is_default boolean NOT NULL DEFAULT true,
    created_by uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_attendance_import_profiles_device_name UNIQUE (device_id, name)
);
CREATE INDEX IF NOT EXISTS ix_attendance_import_profiles_device
    ON attendance_import_profiles (device_id);

CREATE TABLE IF NOT EXISTS attendance_sync_runs (
    id           uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    device_id    uuid NOT NULL REFERENCES attendance_devices(id) ON DELETE CASCADE,
    triggered_by varchar(20) NOT NULL DEFAULT 'scheduled'
                 CHECK (triggered_by IN ('scheduled', 'manual')),
    status       varchar(20) NOT NULL CHECK (status IN ('ok', 'failed', 'disabled')),
    accepted     int NOT NULL DEFAULT 0,
    rejected     int NOT NULL DEFAULT 0,
    message      text,
    started_at   timestamptz NOT NULL DEFAULT now(),
    finished_at  timestamptz
);
CREATE INDEX IF NOT EXISTS ix_attendance_sync_runs_device_started
    ON attendance_sync_runs (device_id, started_at DESC);

COMMENT ON TABLE attendance_device_sync_settings IS
    'إعدادات سحب الحضور عبر الإنترنت لكل جهاز (رابط + اعتماد + محول + فترة) — 0255. الاعتماد الصادر يُخزَّن كما هو على سابقة توكن واتساب.';
COMMENT ON TABLE attendance_import_profiles IS
    'ملفات تعريف ربط أعمدة ملفات الحضور (Excel/CSV) بالحقول الموحدة — 0255.';
COMMENT ON TABLE attendance_sync_runs IS
    'سجل عمليات مزامنة الحضور (مجدولة/يدوية) — 0255.';
