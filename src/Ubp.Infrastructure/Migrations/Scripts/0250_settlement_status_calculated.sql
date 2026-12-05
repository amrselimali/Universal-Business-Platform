-- 0250 — حالة التسوية النهائية 'calculated' في قيد فحص الحالة
-- ---------------------------------------------------------------------------
-- القيد ck_payroll_settlement_status (0178) يسمح بـ ('draft', 'approved',
-- 'posted', 'completed', 'cancelled') فقط، بينما SaveAsync(approve: false)
-- يكتب الحالة 'calculated' — فيفشل حفظ أي تسوية غير معتمدة، ومسار ApproveAsync
-- (وفصل المهام) غير قابل للوصول إطلاقاً. يُوسَّع القيد ليشمل 'calculated'
-- (حارس IF EXISTS على غرار 0244 — يعمل على قاعدة جديدة أو مُرقَّعة).
-- لا تغير حالات الكود: 'calculated'/'approved' هما مفردات الخطة.

ALTER TABLE payroll_final_settlements DROP CONSTRAINT IF EXISTS ck_payroll_settlement_status;
ALTER TABLE payroll_final_settlements ADD CONSTRAINT ck_payroll_settlement_status
    CHECK (status IN ('draft', 'approved', 'posted', 'completed', 'cancelled', 'calculated'));
