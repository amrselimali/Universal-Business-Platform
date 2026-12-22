-- 0345: تثبيت تقارير الشفتات — لقطة كاملة للتقرير عند الإغلاق، ولقطة
-- نهائية عند اعتماد المراجعة، وكل أجيال إعادة الفتح/الإغلاق والإصلاح
-- محفوظة بلا حذف. المفتوح يولّد حياً، والمغلق يعرض لقطته الحالية،
-- والقديم قبل التثبيت يثبت بشكله الحالي عند أول فتح.
CREATE TABLE IF NOT EXISTS shift_report_snapshots (
    id             uuid PRIMARY KEY,
    shift_id       uuid NOT NULL REFERENCES cashier_shifts(id),
    generation     integer NOT NULL,
    source         varchar(32) NOT NULL,
    reason         text NULL,
    schema_version integer NOT NULL DEFAULT 1,
    report_json    jsonb NOT NULL,
    is_current     boolean NOT NULL DEFAULT true,
    captured_at    timestamptz NOT NULL DEFAULT now(),
    captured_by    uuid NULL,
    UNIQUE (shift_id, generation)
);

CREATE INDEX IF NOT EXISTS ix_shift_report_snapshots_current
    ON shift_report_snapshots (shift_id) WHERE is_current;

COMMENT ON TABLE shift_report_snapshots IS
    'Frozen full shift-report snapshots: close, review approval, legacy first open, repair generations.';
