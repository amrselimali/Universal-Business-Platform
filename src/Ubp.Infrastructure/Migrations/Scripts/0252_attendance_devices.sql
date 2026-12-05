-- 0252 — النواة العامة لربط ماكينات الحضور/البصمة (محايدة للبائع)
-- ---------------------------------------------------------------------------
-- (1) attendance_devices — سجل الأجهزة: كود فريد + اسم + نطاق فرع اختياري
--     (NULL = كل الفروع) + هاش مفتاح API (SHA-256، لا يُخزَّن المفتاح الخام
--     أبداً — على نمط توكنات AuthService) + مفعّل/موقوف.
-- (2) attendance_device_employee_codes — ربط كود الموظف لدى الماكينة بموظف
--     النظام؛ قيد فريد على (الجهاز + الكود لدى الماكينة).
-- (3) attendance_ingest_log — سجل كل حدث وارد (مقبول/مرفوض + السبب +
--     الحمولة)؛ منع التكرار بقيد فريد جزئي على الصفوف المقبولة فقط
--     (device_id, device_employee_code, event_timestamp, direction) حتى لا
--     يمنع سطر مرفوض (كود مجهول مثلاً) إعادةَ الإرسال بعد تصحيح الربط.
-- بلا أي DELETE؛ وكل الجداول بلا أسماء بائعين أو روابط خارجية.
CREATE TABLE IF NOT EXISTS attendance_devices (
    id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    code          varchar(50) NOT NULL,
    name          varchar(200) NOT NULL,
    branch_id     uuid REFERENCES branches(id) ON DELETE SET NULL,
    api_key_hash  varchar(64) NOT NULL,
    is_active     boolean NOT NULL DEFAULT true,
    created_by    uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at    timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_attendance_devices_code UNIQUE (code),
    CONSTRAINT ux_attendance_devices_api_key_hash UNIQUE (api_key_hash)
);

CREATE TABLE IF NOT EXISTS attendance_device_employee_codes (
    id                   uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    device_id            uuid NOT NULL REFERENCES attendance_devices(id) ON DELETE CASCADE,
    device_employee_code varchar(100) NOT NULL,
    employee_id          uuid NOT NULL REFERENCES employees(id) ON DELETE RESTRICT,
    created_by           uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at           timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_attendance_device_employee_codes UNIQUE (device_id, device_employee_code)
);
CREATE INDEX IF NOT EXISTS ix_attendance_device_employee_codes_employee
    ON attendance_device_employee_codes (employee_id);

CREATE TABLE IF NOT EXISTS attendance_ingest_log (
    id                   uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    device_id            uuid NOT NULL REFERENCES attendance_devices(id) ON DELETE CASCADE,
    device_employee_code varchar(100) NOT NULL,
    employee_id          uuid REFERENCES employees(id) ON DELETE SET NULL,
    event_timestamp      timestamptz NOT NULL,
    work_date            date NOT NULL,
    -- الاتجاه الأصلي كما ورد (قد يكون غير صالح في صف مرفوض)؛ المقبول in/out فقط.
    direction            varchar(20) NOT NULL,
    device_record_no     varchar(100),
    status               varchar(20) NOT NULL CHECK (status IN ('accepted', 'rejected')),
    reason               varchar(100),
    payload              text,
    received_at          timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_attendance_ingest_log_direction
        CHECK (direction IN ('in', 'out') OR status = 'rejected')
);
-- فريد جزئي على المقبول فقط: إعادة إرسال حدث مقبول تُرفَض (duplicate) بلا
-- ازدواج؛ أما المرفوض فيُعاد إرساله بعد التصحيح دون أن يحجبه القيد.
CREATE UNIQUE INDEX IF NOT EXISTS ux_attendance_ingest_log_duplicate
    ON attendance_ingest_log (device_id, device_employee_code, event_timestamp, direction)
    WHERE status = 'accepted';
CREATE INDEX IF NOT EXISTS ix_attendance_ingest_log_employee_date
    ON attendance_ingest_log (employee_id, work_date) WHERE status = 'accepted';
CREATE INDEX IF NOT EXISTS ix_attendance_ingest_log_device_received
    ON attendance_ingest_log (device_id, received_at DESC);

COMMENT ON TABLE attendance_devices IS
    'أجهزة الحضور/البصمة — سجل محايد للبائع؛ المصادقة بمفتاح API لكل جهاز (هاش SHA-256 فقط) — 0252.';
COMMENT ON TABLE attendance_device_employee_codes IS
    'ربط كود الموظف لدى الماكينة بموظف النظام — 0252.';
COMMENT ON TABLE attendance_ingest_log IS
    'سجل استقبال أحداث الحضور الواردة من الأجهزة (مقبول/مرفوض + السبب) — 0252.';
