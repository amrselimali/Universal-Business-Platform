-- 0330 — ربط جلسة الموظف من نقطة البيع بعداد الجهاز مثل تنفيذ العميل:
--   * metered_asset_id/meter_units على الجلسة، ووحدات العداد مستقلة عن كمية الجلسة.
--   * meter_posted_at يمنع تكرار القراءة عند إعادة فتح الشفت واعتماده ثانية.
--   * الجلسات القديمة بلا جهاز تبقى كما هي (meter_units = 0).

ALTER TABLE employee_sessions
    ADD COLUMN IF NOT EXISTS metered_asset_id uuid REFERENCES fixed_assets(id),
    ADD COLUMN IF NOT EXISTS meter_units numeric(18,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS meter_reading_id uuid
        REFERENCES asset_meter_readings(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS meter_posted_at timestamptz,
    ADD COLUMN IF NOT EXISTS meter_posted_by uuid REFERENCES users(id);

ALTER TABLE employee_sessions
    DROP CONSTRAINT IF EXISTS ck_employee_sessions_meter_units;
ALTER TABLE employee_sessions
    ADD CONSTRAINT ck_employee_sessions_meter_units CHECK (meter_units >= 0);
ALTER TABLE employee_sessions
    DROP CONSTRAINT IF EXISTS ck_employee_sessions_meter_pair;
ALTER TABLE employee_sessions
    ADD CONSTRAINT ck_employee_sessions_meter_pair
        CHECK ((metered_asset_id IS NULL AND meter_units = 0)
               OR (metered_asset_id IS NOT NULL AND meter_units > 0));

CREATE INDEX IF NOT EXISTS ix_employee_sessions_metered_asset
    ON employee_sessions (metered_asset_id) WHERE metered_asset_id IS NOT NULL;

ALTER TABLE asset_meter_readings
    DROP CONSTRAINT IF EXISTS asset_meter_readings_source_check;
ALTER TABLE asset_meter_readings
    ADD CONSTRAINT asset_meter_readings_source_check
        CHECK (source IN ('MANUAL', 'SALES', 'MAINTENANCE_RESET', 'EXECUTION',
                          'EMPLOYEE_SESSION'));

COMMENT ON COLUMN employee_sessions.meter_units IS
    'وحدات عداد الجهاز المستهلكة في جلسة الموظف — مستقلة عن كمية الجلسة (0330)';
COMMENT ON COLUMN employee_sessions.meter_posted_at IS
    'وقت إنشاء قراءة العداد عند اعتماد مراجعة الشفت — يمنع التكرار (0330)';
