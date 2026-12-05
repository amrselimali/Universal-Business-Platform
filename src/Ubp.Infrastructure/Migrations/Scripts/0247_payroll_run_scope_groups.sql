-- 0247 — نطاق الدورة (فرع/مجموعة) + عضوية الموظف في مجموعة (البندان 6+7 من خطة باقي دورة المرتبات)
-- ---------------------------------------------------------------------------
-- كل بند بحارس IF EXISTS / IF NOT EXISTS فيعمل على قاعدة جديدة أو مُرقَّعة.
-- (1) payroll_runs.branch_id: فرع الدورة الإلزامي للدورات الجديدة (يقبل NULL
--     للدورات القديمة — تحتفظ بسلوك «كل فروع المستخدم» بلا backfill).
-- (2) payroll_runs.group_id: مجموعة الدورة الاختيارية — الدورة تُحسب لأعضاء
--     المجموعة فقط داخل فرع الدورة.
-- (3) payroll_employee_profiles.payroll_group_id: مجموعة واحدة لكل موظف
--     (يقبل NULL — بلا مجموعة افتراضياً).
-- ملاحظة: لا ميجريشن لتاريخ الدفع المتوقع — العمود expected_payment_date
--     موجود أصلاً (0120) والمستودع يدخله ويقرؤه.

-- (1) فرع الدورة — 0247
ALTER TABLE payroll_runs
    ADD COLUMN IF NOT EXISTS branch_id uuid REFERENCES branches(id) ON DELETE RESTRICT;

-- (2) مجموعة الدورة — 0247
ALTER TABLE payroll_runs
    ADD COLUMN IF NOT EXISTS group_id uuid REFERENCES payroll_groups(id) ON DELETE SET NULL;

-- (3) مجموعة ملف مرتب الموظف — 0247
ALTER TABLE payroll_employee_profiles
    ADD COLUMN IF NOT EXISTS payroll_group_id uuid REFERENCES payroll_groups(id) ON DELETE SET NULL;

CREATE INDEX IF NOT EXISTS ix_payroll_runs_branch_id
    ON payroll_runs (branch_id);

CREATE INDEX IF NOT EXISTS ix_payroll_runs_group_id
    ON payroll_runs (group_id);

CREATE INDEX IF NOT EXISTS ix_payroll_employee_profiles_group_id
    ON payroll_employee_profiles (payroll_group_id);
