-- 0303 — دورة عمل تسويات المرتبات: سبب إلزامي، منشئ، تعليم الحساب في دورة، إلغاء، وتدقيق
-- ---------------------------------------------------------------------------
-- التسوية كانت draft/approved فقط وبلا ربط ببند من الشاشة، فكانت تُحسب في كل
-- دورة تغطي تاريخ سريانها بلا منع تكرار. هنا:
--   * reason إلزامي (الصفوف القديمة '' ثم يُزال الافتراضي فيلزم الإدخال).
--   * created_by / calculated_in_run_id / calculated_at / cancelled_at / cancelled_by
--     — الحالة calculated تحمل رقم الدورة التي حسبتها فلا تدخل دورة أخرى.
--   * الحالات: draft / approved / calculated / cancelled (بقيود على العمود).
--   * payroll_adjustment_audit: مين أنشأ/عدّل/اعتمد/ألغى/حُسبت في أي دورة وامتى.
-- لا يمسّ أي حساب قائم: كل الصفوف الحالية draft/approved كما هي، والقيمة الافتراضية
-- للحالة الجديدة لا تُطبَّق على صف قائم.
-- ---------------------------------------------------------------------------

ALTER TABLE payroll_adjustments
    ADD COLUMN IF NOT EXISTS reason text NOT NULL DEFAULT '',
    ADD COLUMN IF NOT EXISTS created_by uuid REFERENCES users(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS calculated_in_run_id uuid REFERENCES payroll_runs(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS calculated_at timestamptz,
    ADD COLUMN IF NOT EXISTS cancelled_at timestamptz,
    ADD COLUMN IF NOT EXISTS cancelled_by uuid REFERENCES users(id) ON DELETE SET NULL;

-- يُزال الافتراضي بعد تعبئة الصفوف القديمة فتصبح الخانة إلزامية عند الإدخال.
ALTER TABLE payroll_adjustments ALTER COLUMN reason DROP DEFAULT;

COMMENT ON COLUMN payroll_adjustments.reason IS 'سبب التسوية — إلزامي (0303).';
COMMENT ON COLUMN payroll_adjustments.calculated_in_run_id IS
    'الدورة التي حسبت هذه التسوية؛ بعدها لا تدخل أي دورة أخرى (0303).';

ALTER TABLE payroll_adjustments DROP CONSTRAINT IF EXISTS chk_payroll_adjustments_status;
ALTER TABLE payroll_adjustments ADD CONSTRAINT chk_payroll_adjustments_status
    CHECK (lower(status) IN ('draft', 'approved', 'calculated', 'cancelled'));

CREATE INDEX IF NOT EXISTS ix_payroll_adjustments_calculated_run
    ON payroll_adjustments (calculated_in_run_id);
CREATE INDEX IF NOT EXISTS ix_payroll_adjustments_status
    ON payroll_adjustments (status, effective_date);
CREATE INDEX IF NOT EXISTS ix_payroll_adjustments_item
    ON payroll_adjustments (payroll_item_id, effective_date);

-- بلا مفتاح أجنبي على adjustment_id عمداً: سطر «حُذفت» يبقى بعد حذف التسوية
-- (التدقيق يُحفظ لا يُحذف مع صاحبه).
CREATE TABLE IF NOT EXISTS payroll_adjustment_audit (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    adjustment_id uuid NOT NULL,
    action varchar(20) NOT NULL,
    actor_user_id uuid REFERENCES users(id) ON DELETE SET NULL,
    actor_name text,
    payroll_run_id uuid,
    old_data jsonb,
    new_data jsonb,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_payroll_adjustment_audit_adjustment
    ON payroll_adjustment_audit (adjustment_id, created_at);
