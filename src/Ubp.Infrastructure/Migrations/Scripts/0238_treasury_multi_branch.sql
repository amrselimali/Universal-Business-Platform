-- 0238 — ربط الخزينة بفروع متعددة: جدول ربط treasury_branches
-- الخزينة كانت تُربط بفرع مالك واحد (branch_id) أو بالشركة كلها (is_company_wide)؛
-- الجدول الجديد يضيف الفروع الإضافية كاختيار ثالث، بلا أي تغيير في سلوك الخزائن الحالية:
-- لا backfill — الخزينة الحالية تظهر عبر فرعها المالك أو الشركة كلها كما هي،
-- والشركة كلها لا تحتاج صفوف ربط.
CREATE TABLE IF NOT EXISTS treasury_branches (
    treasury_id uuid NOT NULL REFERENCES treasuries(id) ON DELETE CASCADE,
    branch_id   uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    created_by  uuid NULL REFERENCES users(id) ON DELETE SET NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (treasury_id, branch_id)
);

CREATE INDEX IF NOT EXISTS ix_treasury_branches_branch ON treasury_branches (branch_id);

COMMENT ON TABLE treasury_branches IS 'فروع إضافية مرتبطة بالخزينة بجانب الفرع المالك (treasuries.branch_id) — 0238.';
