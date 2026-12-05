-- 0239 — بند خصم قسط السلفة LOAN_DEDUCTION مزروع افتراضياً (خطة الإصلاح 1، البند 3)
-- ---------------------------------------------------------------------------
-- بند جديد كود LOAN_DEDUCTION: CategoryCode = 'deduction' (وإلا صنّفته الحاسبة
-- إضافةً — PayrollEmployeeCalculator.cs:65)، Nature = 'deduction'،
-- AffectsNetSalary = true، IsTaxable = false، IsInsurable = false، IsVariable = true،
-- + إصدار CalculationType = 'formula' يشير إلى صيغة payroll_formulas كودها
-- LOAN_DEDUCTION_F ونصها LOAN_DEDUCTION (الكود يختلف عن النص عمداً: كود = نص
-- كان يخلق تبعية دائرية في PayrollFormulaService.Validate — الكود _F يشير
-- إلى متغير الإدخال الخارجي LOAN_DEDUCTION)، IsApproved = true،
-- EffectiveFrom = تاريخ الميجريشن.
-- الحساب المربوط (التصحيح المحاسبي 12.5، القرار 11 — معتمد 2026-12-04):
-- payroll_deductions_payable، وإن لم يُضبط فـ payroll_payable؛ وإن كانا فارغين معاً
-- يُبذر البند بحساب NULL (بلا RAISE) — قرار مستر 2026-12-05: التطبيق يبدأ ويعمل
-- عادياً بلا ربط حسابات ترحيل، والرفض يكون وقت التسجيل برسالة واضحة لا وقت التشغيل؛
-- ويُربط الحساب لاحقاً من شاشة البنود بعد ضبط الافتراضي. عند إعادة التشغيل لا
-- يستبدل NULL حساباً مخزّناً غير NULL (COALESCE على المخزّن في ON CONFLICT).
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

    -- إن كان الحساب NULL (لا افتراضي مضبوط) يُبذر البند بلا حساب — بلا RAISE —
    -- حتى لا يُسقط الميجريشن بدء التطبيق على قاعدة لم تُربط حسابات ترحيلها بعد
    -- (قرار مستر 2026-12-05). الرفض يكون وقت التسجيل لا وقت التشغيل.

    INSERT INTO payroll_formulas (code, name_ar, expression)
    VALUES ('LOAN_DEDUCTION_F', 'خصم قسط السلفة', 'LOAN_DEDUCTION')
    ON CONFLICT (code) DO UPDATE
        SET name_ar = EXCLUDED.name_ar,
            expression = EXCLUDED.expression,
            version = payroll_formulas.version + 1;

    INSERT INTO payroll_items
        (code, name_ar, name_en, category_code, nature, account_id, is_variable,
         affects_net_salary, is_taxable, is_insurable, is_active)
    VALUES ('LOAN_DEDUCTION', 'خصم قسط السلفة', 'Loan installment deduction',
            'deduction', 'deduction', v_account_id, true, true, false, false, true)
    ON CONFLICT (code) DO UPDATE
        SET name_ar = EXCLUDED.name_ar,
            name_en = EXCLUDED.name_en,
            category_code = EXCLUDED.category_code,
            nature = EXCLUDED.nature,
            -- لا يستبدل NULL حساباً مخزّناً: إعادة التشغيل بلا افتراضي مضبوط تُبقي الربط القديم.
            account_id = COALESCE(EXCLUDED.account_id, payroll_items.account_id),
            is_variable = EXCLUDED.is_variable,
            affects_net_salary = EXCLUDED.affects_net_salary,
            is_taxable = EXCLUDED.is_taxable,
            is_insurable = EXCLUDED.is_insurable,
            is_active = EXCLUDED.is_active
    RETURNING id INTO v_item_id;

    INSERT INTO payroll_item_versions
        (payroll_item_id, effective_from, calculation_type, formula_code, is_approved)
    VALUES (v_item_id, CURRENT_DATE, 'formula', 'LOAN_DEDUCTION_F', true)
    ON CONFLICT (payroll_item_id, effective_from) DO NOTHING;
END
$$;
