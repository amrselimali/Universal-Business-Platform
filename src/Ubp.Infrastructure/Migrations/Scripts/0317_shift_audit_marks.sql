-- 0317 — علامات Audit على صفوف تقرير الشفت المغلق تحت المراجعة.
-- كل علامة مرتبطة بهوية صف ثابتة داخل الشفت (قسم + مفتاح مصدر الصف)،
-- وتُحفظ فوراً ويمكن إلغاؤها قبل اعتماد مراجعة الشفت، ثم تُقفل بعد الاعتماد.
CREATE TABLE IF NOT EXISTS shift_audit_marks (
    id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    shift_id    uuid NOT NULL REFERENCES cashier_shifts(id) ON DELETE CASCADE,
    section     varchar(20) NOT NULL
                CHECK (section IN ('collections', 'expenses', 'cash_counts')),
    row_key     varchar(200) NOT NULL,
    is_marked   boolean NOT NULL DEFAULT true,
    marked_by   uuid REFERENCES users(id) ON DELETE SET NULL,
    marked_at   timestamptz NOT NULL DEFAULT now(),
    created_at  timestamptz NOT NULL DEFAULT now(),
    updated_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_shift_audit_marks_row UNIQUE (shift_id, section, row_key)
);

CREATE INDEX IF NOT EXISTS ix_shift_audit_marks_shift
    ON shift_audit_marks (shift_id);

COMMENT ON TABLE shift_audit_marks IS
    'علامات Audit على صفوف تقرير الشفت بهوية صف ثابتة — 0317.';
