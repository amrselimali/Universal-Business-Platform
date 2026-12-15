-- 0301 — خصم جلسات الموظفين من المرتب (بند نظام تلقائي)
-- جلسة الموظف كانت تسجل مديونية فقط بلا مسار لخصمها من المرتب. هنا:
--   * عمود employee_session_id على تسويات السلف لربط استهلاك المحرك بالجلسة
--     (صف فريد لكل دورة+جلسة فلا خصم مزدوج عند إعادة الحساب).
--   * بند نظام EMPLOYEE_SESSION_DEDUCTION بنمط بندي السلفة والجزاء:
--     يُحسب تلقائياً لكل الموظفين بلا تفعيل في الملف، وصيغته متغيره نفسه.
-- الجلسة المرحّلة غير المسوّاة حتى نهاية فترة المتغيرات تُخصم في الدورة،
-- وتسوية الاستهلاك تُرحَّل مع الدورة فتُقفل مديونية الجلسة على حسابها.
ALTER TABLE employee_advance_settlements
    ADD COLUMN IF NOT EXISTS employee_session_id uuid
        REFERENCES employee_sessions(id) ON DELETE SET NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_emp_adv_settle_engine_session
    ON employee_advance_settlements (payroll_run_id, employee_session_id)
    WHERE origin = 'engine' AND employee_session_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_emp_adv_settle_session
    ON employee_advance_settlements (employee_session_id)
    WHERE employee_session_id IS NOT NULL;

DO $$
DECLARE
    v_account_id uuid;
    v_item_id uuid;
BEGIN
    SELECT COALESCE(
               (SELECT account_id FROM posting_defaults
                WHERE setting_key = 'payroll_deductions_payable' AND account_id IS NOT NULL),
               (SELECT account_id FROM posting_defaults
                WHERE setting_key = 'payroll_payable' AND account_id IS NOT NULL))
      INTO v_account_id;

    INSERT INTO payroll_formulas (code, name_ar, expression)
    VALUES ('EMPLOYEE_SESSION_DEDUCTION_F', 'خصم جلسات الموظفين', 'EMPLOYEE_SESSION_DEDUCTION')
    ON CONFLICT (code) DO UPDATE
        SET name_ar = EXCLUDED.name_ar,
            expression = EXCLUDED.expression,
            version = payroll_formulas.version + 1;

    INSERT INTO payroll_items
        (code, name_ar, name_en, category_code, nature, account_id, is_variable,
         affects_net_salary, is_taxable, is_insurable, is_active)
    VALUES ('EMPLOYEE_SESSION_DEDUCTION', 'خصم جلسات الموظفين', 'Employee sessions deduction',
            'deduction', 'deduction', v_account_id, true, true, false, false, true)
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
    VALUES (v_item_id, CURRENT_DATE, 'formula', 'EMPLOYEE_SESSION_DEDUCTION_F', true)
    ON CONFLICT (payroll_item_id, effective_from) DO NOTHING;
END
$$;
