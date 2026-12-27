-- 0364 — «تنبيهات احتساب المرتبات» النصية التي يضيفها صاحب المشروع بنفسه
-- ويفعّلها/يعطّلها من شاشة إعداد المرتبات. التنبيه إما للشركة كلها
-- (branch_id فارغ) فيظهر في أي دورة، أو لفرع معين فيظهر فقط لو الفرع
-- ضمن فروع دورة الاحتساب. العرض في تاب «تنبيهاتي» بملاحظات الدورة عند
-- كل احتساب وإعادة احتساب هو الزيادة التالية؛ هذه الهجرة للإدارة فقط.
CREATE TABLE IF NOT EXISTS payroll_calculation_alerts (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    message text NOT NULL CHECK (length(btrim(message)) > 0),
    branch_id uuid REFERENCES branches(id),
    is_enabled boolean NOT NULL DEFAULT true,
    sort_order integer NOT NULL DEFAULT 0,
    created_by uuid,
    updated_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_payroll_calculation_alerts_enabled_branch
    ON payroll_calculation_alerts (is_enabled, branch_id, sort_order);
COMMENT ON TABLE payroll_calculation_alerts IS
    'تنبيهات نصية يدوية تظهر في تاب «تنبيهاتي» بملاحظات دورة المرتبات عند الاحتساب؛ فرع فارغ يعني الشركة كلها (0364).';
