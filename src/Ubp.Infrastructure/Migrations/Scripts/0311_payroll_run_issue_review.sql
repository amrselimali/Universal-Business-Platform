-- 0311 — مراجعة ملاحظات دورة المرتبات: تعليق حر و«موافقة» (الحالة مشتقة)
-- ---------------------------------------------------------------------------
-- الملاحظة تبقى «مغلقة» إذا عُلِّمت موافقة أو تجاوزاً (أي منهما)، وغير ذلك مفتوحة.
-- «مغلقة» ليست عموداً — تُحسب من is_approved OR is_overridden فلا تتضارب حالتان.
-- التجاوز كان موجوداً (0120: is_overridden/override_reason/overridden_by) ولا يُكرَّر.

ALTER TABLE payroll_run_issues
    ADD COLUMN IF NOT EXISTS comment text;
ALTER TABLE payroll_run_issues
    ADD COLUMN IF NOT EXISTS is_approved boolean NOT NULL DEFAULT false;
ALTER TABLE payroll_run_issues
    ADD COLUMN IF NOT EXISTS approved_by uuid REFERENCES users(id) ON DELETE SET NULL;
ALTER TABLE payroll_run_issues
    ADD COLUMN IF NOT EXISTS approved_at timestamptz;

COMMENT ON COLUMN payroll_run_issues.comment IS
    'تعليق حر على الملاحظة يُحفظ من شاشة ملاحظات الدورة (0311).';
COMMENT ON COLUMN payroll_run_issues.is_approved IS
    'موافقة على الملاحظة — تُغلقها مثل التجاوز (الحالة = موافقة أو تجاوز) (0311).';
