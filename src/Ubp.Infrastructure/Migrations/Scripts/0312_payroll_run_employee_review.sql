-- 0312 — مراجعة حالة حساب الموظف داخل نفس الدورة: تعليق وموافقة وتجاوز
-- تُحفظ على سجل الموظف في الدورة نفسه وتبقى بعد إعادة الحساب.
ALTER TABLE payroll_run_employees ADD COLUMN IF NOT EXISTS review_comment text;
ALTER TABLE payroll_run_employees ADD COLUMN IF NOT EXISTS is_approved boolean NOT NULL DEFAULT false;
ALTER TABLE payroll_run_employees ADD COLUMN IF NOT EXISTS approved_by uuid REFERENCES users(id) ON DELETE SET NULL;
ALTER TABLE payroll_run_employees ADD COLUMN IF NOT EXISTS approved_at timestamptz;
ALTER TABLE payroll_run_employees ADD COLUMN IF NOT EXISTS is_overridden boolean NOT NULL DEFAULT false;
ALTER TABLE payroll_run_employees ADD COLUMN IF NOT EXISTS overridden_by uuid REFERENCES users(id) ON DELETE SET NULL;
ALTER TABLE payroll_run_employees ADD COLUMN IF NOT EXISTS overridden_at timestamptz;
COMMENT ON COLUMN payroll_run_employees.review_comment IS 'تعليق مراجعة حالة حساب الموظف داخل نفس الدورة (0312).';
