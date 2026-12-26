-- 0362 — فترات فتح الشفت الفعلية
-- إعادة فتح شفت قديم كانت تمسح closed_at وتُبقي opened_at الأصلي،
-- فتمتد نافذة تحصيله فوق الشفتات التالية وتُحسب إيصالاتها فيه وفيها
-- (تكرار في الإيراد النقدي وتحصيلات الشفتات ورسم إدارة الفرع).
-- من الآن لكل فتح/إعادة فتح فترة مستقلة، ونافذة التحصيل هي فترات
-- الفتح الفعلية فقط. الشفتات القائمة تُرحَّل بفترة واحدة [الفتح، الإقفال]
-- كما هي: من أُعيد فتحه وأُقفل قبل هذه الهجرة تبقى فترته ممتدة كما
-- سُجلت، ولا تُصحح بياناته هنا (تحتاج معاينة وموافقة منفصلة).

CREATE TABLE IF NOT EXISTS shift_open_periods (
    id        uuid PRIMARY KEY,
    shift_id  uuid NOT NULL REFERENCES cashier_shifts(id) ON DELETE CASCADE,
    opened_at timestamptz NOT NULL,
    closed_at timestamptz,
    CONSTRAINT ck_shift_open_period_window
        CHECK (closed_at IS NULL OR closed_at >= opened_at)
);

CREATE INDEX IF NOT EXISTS ix_shift_open_periods_shift
    ON shift_open_periods (shift_id, opened_at);

CREATE UNIQUE INDEX IF NOT EXISTS ux_shift_open_period_open
    ON shift_open_periods (shift_id) WHERE closed_at IS NULL;

INSERT INTO shift_open_periods (id, shift_id, opened_at, closed_at)
SELECT gen_random_uuid(), s.id, s.opened_at, s.closed_at
FROM cashier_shifts s
WHERE NOT EXISTS (
    SELECT 1 FROM shift_open_periods p WHERE p.shift_id = s.id);

COMMENT ON TABLE shift_open_periods IS
    'فترات الفتح الفعلية لكل شفت (فتح أول وإعادة فتح)؛ نافذة تحصيل الشفت هي هذه الفترات فقط.';
