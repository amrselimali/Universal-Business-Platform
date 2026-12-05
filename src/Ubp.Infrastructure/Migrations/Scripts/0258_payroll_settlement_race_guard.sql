-- 0258 — حراس دورة المرتبات والتسوية النهائية (مجموعة ب)
-- ---------------------------------------------------------------------------
-- (1) فهرس فريد جزئي: تسوية نهائية معتمدة واحدة قائمة لكل موظف — يحمي سباق
--     الاعتماد المزدوج على مستوى قاعدة البيانات (المشكلة 10). الإلغاء يحرر
--     الموظف (الحالة تصبح 'cancelled' فلا يطالها الفهرس الجزئي).
-- (2) أعمدة تتبع على payroll_final_settlements: صافي شهر الإنهاء المحاكى
--     (net_salary)، وعلامة شمول صافي الشهر في قيد استحقاق التسوية
--     (includes_month_net)، وربط صف سلفة المطالبة (claim_advance_id)، وحالة
--     الموظف السابقة قبل الإنهاء (prev_profile_status / prev_employee_active)
--     لاستعادتها عند إلغاء تسوية معتمدة، وحقول الإلغاء (cancelled_at/by/note).
-- (3) علامة صف سلفة المطالبة على employee_advances (is_settlement_claim)
--     مع تعبئة رجعية للصفوف القائمة من نص الملاحظة التي يكتبها
--     CreateSettlementClaimAdvanceAsync — لظهور رصيد المطالبة وتمييز صفوفها.
-- كل بند بحارس IF NOT EXISTS فيعمل على قاعدة جديدة أو مُرقَّعة.

-- (1) تسوية معتمدة واحدة قائمة لكل موظف — المشكلة 10
CREATE UNIQUE INDEX IF NOT EXISTS ux_payroll_final_settlements_approved_employee
    ON payroll_final_settlements (employee_id) WHERE status = 'approved';

-- (2) أعمدة تتبع التسوية النهائية — المشكلات 1 و4 و9 و11
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS net_salary numeric(19,4) NOT NULL DEFAULT 0;
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS includes_month_net boolean NOT NULL DEFAULT false;
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS claim_advance_id uuid REFERENCES employee_advances(id) ON DELETE SET NULL;
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS prev_profile_status varchar(30);
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS prev_employee_active boolean;
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS cancelled_at timestamptz;
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS cancelled_by uuid REFERENCES users(id) ON DELETE SET NULL;
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS cancel_note text;

CREATE INDEX IF NOT EXISTS ix_payroll_final_settlements_claim_advance
    ON payroll_final_settlements (claim_advance_id)
    WHERE claim_advance_id IS NOT NULL;

-- (3) علامة سلفة المطالبة — المشكلة 11
ALTER TABLE employee_advances
    ADD COLUMN IF NOT EXISTS is_settlement_claim boolean NOT NULL DEFAULT false;

UPDATE employee_advances
SET is_settlement_claim = true
WHERE is_settlement_claim = false
  AND notes LIKE 'مطالبة على الموظف من تسوية نهائية%';

CREATE INDEX IF NOT EXISTS ix_employee_advances_settlement_claim
    ON employee_advances (employee_id, is_settlement_claim)
    WHERE is_settlement_claim;
