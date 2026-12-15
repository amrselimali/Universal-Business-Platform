-- 0295 — فصل خصم التأخير عن خصم الغياب (بلا أي تغيير في إجمالي الخصم)
-- ---------------------------------------------------------------------------
-- كان التأخير يُدمج في ساعات الغياب (absence_hours) ويُسعَّر بنداً واحداً
-- (ABSENCE_DEDUCTION). هنا يُفصل مالياً:
--   (أ) attendance_daily.late_hours: الجزء المتأخر من اليوم كما تحسبه قواعد
--       الوردية (نفس منطق PayrollShiftService)، وabsence_hours يصبح الغياب
--       الصافي بلا هذا الجزء. مجموع العمودين = الرقم المدمج القديم بالحرف،
--       فلا يتغير أي مبلغ على الموظف. الصفوف القائمة تبقى كما هي (late_hours = 0)
--       فكل رقم محسوب سابقاً ثابت، ولا يُعاد أي احتساب تلقائي.
--   (ب) بند نظامي LATE_DEDUCTION (خصم، صيغته LATE_DEDUCTION_F ونصها
--       LATE_DEDUCTION) على نمط 0253 — يغذّيه متغير LATE_DEDUCTION من
--       PayrollInputsBuilder بنفس سعر الساعة المستخدم في خصم الغياب.
-- بند LATE_DEDUCTION قد يكون موجوداً من قوالب الأنشطة كبند خصم عادي (بلا
-- معادلة)، فيُحوَّل هنا إلى بند معادلة لأن المحرك يغذّيه بالمتغير الآن.
-- ---------------------------------------------------------------------------

ALTER TABLE attendance_daily
    ADD COLUMN IF NOT EXISTS late_hours numeric(10,2) NOT NULL DEFAULT 0;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_attendance_daily_late_hours') THEN
        ALTER TABLE attendance_daily
            ADD CONSTRAINT ck_attendance_daily_late_hours CHECK (late_hours >= 0);
    END IF;
END
$$;

COMMENT ON COLUMN attendance_daily.late_hours IS
    'ساعات التأخير المفصولة عن الغياب (0295)؛ absence_hours غياب صافي، ومجموعهما = الرقم المدمج القديم.';

DO $$
DECLARE
    v_deduction_account_id uuid;
    v_item_id uuid;
BEGIN
    SELECT COALESCE(
               (SELECT account_id FROM posting_defaults
                WHERE setting_key = 'payroll_deductions_payable' AND account_id IS NOT NULL),
               (SELECT account_id FROM posting_defaults
                WHERE setting_key = 'payroll_payable' AND account_id IS NOT NULL))
      INTO v_deduction_account_id;

    INSERT INTO payroll_formulas (code, name_ar, expression)
    VALUES ('LATE_DEDUCTION_F', 'خصم التأخير', 'LATE_DEDUCTION')
    ON CONFLICT (code) DO UPDATE
        SET name_ar = EXCLUDED.name_ar,
            expression = EXCLUDED.expression,
            version = payroll_formulas.version + 1;

    INSERT INTO payroll_items
        (code, name_ar, name_en, category_code, nature, account_id, is_variable,
         affects_net_salary, is_taxable, is_insurable, is_active)
    VALUES ('LATE_DEDUCTION', 'خصم التأخير', 'Late deduction',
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
    VALUES (v_item_id, CURRENT_DATE, 'formula', 'LATE_DEDUCTION_F', true)
    ON CONFLICT (payroll_item_id, effective_from) DO UPDATE
        SET calculation_type = EXCLUDED.calculation_type,
            formula_code = EXCLUDED.formula_code,
            is_approved = EXCLUDED.is_approved;
END
$$;
