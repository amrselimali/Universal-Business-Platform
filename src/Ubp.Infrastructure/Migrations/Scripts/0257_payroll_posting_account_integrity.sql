-- 0257 — سلامة ترحيل المرتبات: أعلام الإلزام + منع جزاء بلا سطر مصدر
-- (مجموعة أ — بنود تقرير دورة المرتبات 2026-12-05: الحرجة §1، طفيفة 9 و12)
--
-- (أ) أعلام is_required في posting_default_types تصحَّح لتطابق الكود:
--   - payroll_deductions_payable: مطلوب في اعتماد التسوية النهائية وتصفيتها
--     (Need في PayrollSettlementService) وفي ترحيل الدورة (Need في PayrollPostingService).
--   - payroll_tax_payable وpayroll_insurance_payable: مطلوبان في ترحيل الدورة
--     (Need في PayrollPostingService — بلا احتياطي صامت على payroll_payable).
--   - employee_penalties: مطلوب وقت التشغيل (يرمي validation.posting_account_missing
--     عند غيابه في EmployeeAdvanceRepository.Charges).
--   لا يطال التحديث حساباتٍ مضبوطة أصلاً؛ يصحح العلم فقط.
UPDATE posting_default_types SET is_required = true
WHERE key IN ('payroll_deductions_payable', 'payroll_tax_payable',
              'payroll_insurance_payable', 'employee_penalties');

-- (ب) جزاء جديد بلا source_line_id مرفوض عند الإنشاء (طفيفة 12): كل مسارات
-- الإنشاء الحالية تمرّر سطر قيد المدين (شاشة السلف، عجز الخزينة، تنفيذ العلاج
-- من الحجز ومن POS)، فالتريجر لا يكسر أي مسار قائم. الصفوف القديمة NULL
-- (قبل هذا الميجريشن) لا يطالها التريجر إطلاقاً — تُراجَع عبر سكربت الفحص الحي
-- (SELECT من employee_penalties حيث source_line_id IS NULL) ولا تُخترَع لها سطور.
CREATE OR REPLACE FUNCTION fn_employee_penalty_require_source_line()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.source_line_id IS NULL THEN
        RAISE EXCEPTION 'PAYROLL_PENALTY_SOURCE_LINE_REQUIRED: cannot create an employee penalty without a source journal line (source_line_id).';
    END IF;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_employee_penalty_require_source_line ON employee_penalties;
CREATE TRIGGER trg_employee_penalty_require_source_line
BEFORE INSERT ON employee_penalties
FOR EACH ROW EXECUTE FUNCTION fn_employee_penalty_require_source_line();
