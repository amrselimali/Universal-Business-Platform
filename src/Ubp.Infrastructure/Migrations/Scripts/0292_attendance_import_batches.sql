-- 0292 — دفعات استيراد البصمة وإلغاؤها وحذف بصمة/يوم وتراجع الاعتماد.
-- ---------------------------------------------------------------------------
-- (1) attendance_import_batches — دفعة استيراد واحدة (ملف/سحب/واجهة) قابلة
--     للإلغاء كاملة بسبب وتدقيق؛ الأحداث القديمة بلا دفعة تبقى كما هي
--     وتُعالج بحذف بصمة/يوم.
-- (2) attendance_ingest_log.import_batch_id يربط كل حدث بدفعته، وحالة
--     'cancelled' للحدث الملغي (إلغاء دفعة أو حذف بصمة) بدل الحذف الفعلي،
--     فيخرج من إعادة حساب اليومية ومن قيد منع التكرار فيمكن إعادة الاستيراد.
CREATE TABLE IF NOT EXISTS attendance_import_batches (
    id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    device_id     uuid NOT NULL REFERENCES attendance_devices(id) ON DELETE RESTRICT,
    source        varchar(20) NOT NULL DEFAULT 'file'
                  CHECK (source IN ('file', 'pull', 'api')),
    file_name     varchar(300),
    status        varchar(20) NOT NULL DEFAULT 'active'
                  CHECK (status IN ('active', 'cancelled')),
    accepted_count integer NOT NULL DEFAULT 0,
    rejected_count integer NOT NULL DEFAULT 0,
    created_by    uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at    timestamptz NOT NULL DEFAULT now(),
    cancelled_by  uuid REFERENCES users(id) ON DELETE SET NULL,
    cancelled_at  timestamptz,
    cancel_reason text
);
CREATE INDEX IF NOT EXISTS ix_attendance_import_batches_device_created
    ON attendance_import_batches (device_id, created_at DESC);

ALTER TABLE attendance_ingest_log
    ADD COLUMN IF NOT EXISTS import_batch_id uuid
        REFERENCES attendance_import_batches(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS cancelled_by uuid REFERENCES users(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS cancelled_at timestamptz,
    ADD COLUMN IF NOT EXISTS cancel_reason text;

ALTER TABLE attendance_ingest_log
    DROP CONSTRAINT IF EXISTS attendance_ingest_log_status_check;
ALTER TABLE attendance_ingest_log
    ADD CONSTRAINT attendance_ingest_log_status_check
        CHECK (status IN ('accepted', 'rejected', 'cancelled'));

CREATE INDEX IF NOT EXISTS ix_attendance_ingest_log_batch
    ON attendance_ingest_log (import_batch_id) WHERE import_batch_id IS NOT NULL;

COMMENT ON TABLE attendance_import_batches IS
    'دفعات استيراد البصمة القابلة للإلغاء بسبب وتدقيق — 0292.';
COMMENT ON COLUMN attendance_ingest_log.import_batch_id IS
    'دفعة الاستيراد التي جاء منها الحدث؛ NULL للأحداث قبل 0292.';
