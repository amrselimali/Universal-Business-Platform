-- 0253 — قاعدة خصم الغياب والإضافي + بندا ABSENCE_DEDUCTION وOVERTIME
-- ---------------------------------------------------------------------------
-- (أ) جدول قاعدة خصم الغياب والإضافي (صف واحد على مستوى الشركة)، على نمط
-- payroll_loan_settings (0249). القاعدة الموثقة (أيام تقويمية، متسقة مع التنسيب):
--   الأجر اليومي = راتب الأساس المنسَّب ÷ أيام فترة الدورة التقويمية؛
--   الأجر الساعي = الأجر اليومي ÷ ساعات يوم العمل؛
--   خصم الغياب = ساعات الغياب × الأجر الساعي، مقفولاً بالراتب الإجمالي المنسَّب كحد أقصى؛
--   مبلغ الإضافي = ساعات الإضافي × الأجر الساعي × معامل الإضافي،
--   وتغلب عليه قيمة يدوية مدخلة لبند الإضافي في الدورة إن وُجدت.
-- راتب الأساس: 'gross' (الإجمالي) أو 'insurable' (التأميني، وإن غاب فالإجمالي).
-- القيم المزروعة قابلة للتعديل من قسم «قاعدة خصم الغياب والإضافي» في شاشة الحضور.
-- (ب) بندا الحساب: ABSENCE_DEDUCTION (خصم، صيغته ABSENCE_DEDUCTION_F ونصها
-- ABSENCE_DEDUCTION) وOVERTIME (استحقاق، صيغته OVERTIME_F ونصها OVERTIME_AMOUNT) —
-- الكود يختلف عن النص عمداً كما في 0239/0240 (كود = نص كان يخلق تبعية دائرية
-- في PayrollFormulaService.Validate).
-- الحساب المربوط: خصم الغياب على payroll_deductions_payable (وإلا payroll_payable)،
-- والإضافي على payroll_salary_expense؛ وإن لم يُضبط الحساب يُبذر البند بلا حساب
-- (account_id يقبل NULL) ويُربط لاحقاً من شاشة البنود — بلا RAISE، حتى لا يُسقط
-- الميجريشن قاعدةً جديدة لم تُضبط حسابات ترحيلها بعد (انحراف مقصود عن نمط 0239/0240).

CREATE TABLE IF NOT EXISTS payroll_attendance_settings (
    id                   uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    absence_enabled      boolean NOT NULL DEFAULT true,
    absence_basis        varchar(20) NOT NULL DEFAULT 'gross',
    hours_per_day        numeric(5,2) NOT NULL DEFAULT 8,
    overtime_multiplier  numeric(5,2) NOT NULL DEFAULT 1,
    updated_by           uuid REFERENCES users(id) ON DELETE SET NULL,
    updated_at           timestamptz NOT NULL DEFAULT now(),
    CHECK (absence_basis IN ('gross', 'insurable')),
    CHECK (hours_per_day > 0 AND hours_per_day <= 24),
    CHECK (overtime_multiplier >= 0 AND overtime_multiplier <= 10)
);

-- بذر الصف الواحد (مرة واحدة فقط):
-- خصم الغياب مفعّل، أساسه الراتب الإجمالي، يوم العمل 8 ساعات، معامل الإضافي 1.
INSERT INTO payroll_attendance_settings
    (absence_enabled, absence_basis, hours_per_day, overtime_multiplier)
SELECT true, 'gross', 8, 1
WHERE NOT EXISTS (SELECT 1 FROM payroll_attendance_settings);

DO $$
DECLARE
    v_deduction_account_id uuid;
    v_overtime_account_id uuid;
    v_item_id uuid;
BEGIN
    SELECT COALESCE(
               (SELECT account_id FROM posting_defaults
                WHERE setting_key = 'payroll_deductions_payable' AND account_id IS NOT NULL),
               (SELECT account_id FROM posting_defaults
                WHERE setting_key = 'payroll_payable' AND account_id IS NOT NULL))
      INTO v_deduction_account_id;

    SELECT account_id INTO v_overtime_account_id
      FROM posting_defaults
     WHERE setting_key = 'payroll_salary_expense' AND account_id IS NOT NULL;

    INSERT INTO payroll_formulas (code, name_ar, expression)
    VALUES ('ABSENCE_DEDUCTION_F', 'خصم الغياب', 'ABSENCE_DEDUCTION')
    ON CONFLICT (code) DO UPDATE
        SET name_ar = EXCLUDED.name_ar,
            expression = EXCLUDED.expression,
            version = payroll_formulas.version + 1;

    INSERT INTO payroll_formulas (code, name_ar, expression)
    VALUES ('OVERTIME_F', 'أجر الإضافي', 'OVERTIME_AMOUNT')
    ON CONFLICT (code) DO UPDATE
        SET name_ar = EXCLUDED.name_ar,
            expression = EXCLUDED.expression,
            version = payroll_formulas.version + 1;

    INSERT INTO payroll_items
        (code, name_ar, name_en, category_code, nature, account_id, is_variable,
         affects_net_salary, is_taxable, is_insurable, is_active)
    VALUES ('ABSENCE_DEDUCTION', 'خصم الغياب', 'Absence deduction',
            'deduction', 'deduction', v_deduction_account_id, true, true, false, false, true)
    ON CONFLICT (code) DO UPDATE
        SET name_ar = EXCLUDED.name_ar,
            name_en = EXCLUDED.name_en,
            category_code = EXCLUDED.category_code,
            nature = EXCLUDED.nature,
            account_id = COALESCE(EXCLUDED.account_id, payroll_items.account_id),
            is_variable = EXCLUDED.is_variable,
            affects_net_salary = EXCLUDED.affects_net_salary,
            is_taxable = EXCLUDED.is_taxable,
            is_insurable = EXCLUDED.is_insurable,
            is_active = EXCLUDED.is_active
    RETURNING id INTO v_item_id;

    INSERT INTO payroll_item_versions
        (payroll_item_id, effective_from, calculation_type, formula_code, is_approved)
    VALUES (v_item_id, CURRENT_DATE, 'formula', 'ABSENCE_DEDUCTION_F', true)
    ON CONFLICT (payroll_item_id, effective_from) DO NOTHING;

    INSERT INTO payroll_items
        (code, name_ar, name_en, category_code, nature, account_id, is_variable,
         affects_net_salary, is_taxable, is_insurable, is_active)
    VALUES ('OVERTIME', 'أجر ساعات الإضافي', 'Overtime pay',
            'earning', 'addition', v_overtime_account_id, true, true, true, true, true)
    ON CONFLICT (code) DO UPDATE
        SET name_ar = EXCLUDED.name_ar,
            name_en = EXCLUDED.name_en,
            category_code = EXCLUDED.category_code,
            nature = EXCLUDED.nature,
            account_id = COALESCE(EXCLUDED.account_id, payroll_items.account_id),
            is_variable = EXCLUDED.is_variable,
            affects_net_salary = EXCLUDED.affects_net_salary,
            is_taxable = EXCLUDED.is_taxable,
            is_insurable = EXCLUDED.is_insurable,
            is_active = EXCLUDED.is_active
    RETURNING id INTO v_item_id;

    INSERT INTO payroll_item_versions
        (payroll_item_id, effective_from, calculation_type, formula_code, is_approved)
    VALUES (v_item_id, CURRENT_DATE, 'formula', 'OVERTIME_F', true)
    ON CONFLICT (payroll_item_id, effective_from) DO NOTHING;
END
$$;
