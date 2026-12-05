-- 0240 — جدول الجزاءات + جدول أقساط الجزاءات + بند خصم الجزاءات المزروع
--        + عمودا superseded_at / origin (خطة الإصلاح 1، البنود 5 و6 و10 والبند 2)
-- ---------------------------------------------------------------------------
-- (1) employee_penalties — على نمط employee_advances (0084): بلا عمود حالة مخزَّن،
--     الحالة مشتقة من المتبقي (amount − SUM التسويات على source_line_id).
-- (2) employee_penalty_installments — على نمط employee_advance_installments حرفياً (0226).
-- (3) superseded_at على employee_advance_installments — إعادة بناء الخطة إحلال لا حذف.
-- (4) origin على employee_advance_settlements + الفهرسان الفريدان الجزئيان لصفوف
--     استهلاك المحرك (المفتاح الطبيعي payroll_run_id + installment_id / source_line_id).
-- (5) بند PENALTY_DEDUCTION بنفس نمط البند 3: الحساب المربوط
--     payroll_deductions_payable (?? payroll_payable) — التصحيح 12.5، القرار 11 —
--     وإن كانا فارغين معاً يُبذر البند بحساب NULL (بلا RAISE) — قرار مستر 2026-12-05:
--     التطبيق يبدأ ويعمل عادياً بلا ربط حسابات ترحيل، والرفض يكون وقت التسجيل
--     برسالة واضحة لا وقت التشغيل؛ ويُربط الحساب لاحقاً من شاشة البنود بعد ضبط
--     الافتراضي. عند إعادة التشغيل لا يستبدل NULL حساباً مخزّناً غير NULL
--     (COALESCE على المخزّن في ON CONFLICT).

-- (1) جدول الجزاءات — 0240
CREATE TABLE IF NOT EXISTS employee_penalties (
    id                uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    branch_id         uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    doc_no            varchar(30),
    doc_date          date NOT NULL,
    employee_id       uuid NOT NULL REFERENCES employees(id) ON DELETE RESTRICT,
    kind              varchar(20) NOT NULL
                      CHECK (kind IN ('complaint', 'shortage', 'treatment', 'manual')),
    source_type       varchar(40),
    source_line_id    uuid REFERENCES journal_entry_lines(id) ON DELETE SET NULL,
    journal_entry_id  uuid REFERENCES journal_entries(id) ON DELETE SET NULL,
    debit_account_id  uuid NOT NULL REFERENCES accounts(id) ON DELETE RESTRICT,
    credit_account_id uuid REFERENCES accounts(id) ON DELETE RESTRICT,
    amount            numeric(18,2) NOT NULL CHECK (amount > 0),
    notes             varchar(500),
    created_by        uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at        timestamptz NOT NULL DEFAULT now()
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_employee_penalties_no
    ON employee_penalties (branch_id, doc_no) WHERE doc_no IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_employee_penalties_employee_date
    ON employee_penalties (employee_id, doc_date);
CREATE INDEX IF NOT EXISTS ix_employee_penalties_source_line
    ON employee_penalties (source_line_id);

COMMENT ON TABLE employee_penalties IS
    'جزاءات الموظفين (شكوى / عجز نقدية / علاج / يدوي) — المصدر الثاني لخصومات المرتب بجانب السلف؛ كل صف يشير إلى سطر القيد المدين وقيدِه — 0240.';

-- (2) جدول أقساط الجزاءات — 0240
CREATE TABLE IF NOT EXISTS employee_penalty_installments (
    id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    penalty_id  uuid NOT NULL REFERENCES employee_penalties(id) ON DELETE CASCADE,
    no          integer NOT NULL CHECK (no > 0),
    due_date    date NOT NULL,
    amount      numeric(18,4) NOT NULL CHECK (amount > 0),
    paid_amount numeric(18,4) NOT NULL DEFAULT 0,
    status      varchar(12) NOT NULL DEFAULT 'open'
                CHECK (status IN ('open', 'partial', 'paid')),
    superseded_at timestamptz NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_emp_penalty_installment_due
    ON employee_penalty_installments (due_date, status);
CREATE INDEX IF NOT EXISTS ix_emp_penalty_installment_penalty
    ON employee_penalty_installments (penalty_id);
-- فريد جزئي على الأقساط الحية فقط (لا قيد UNIQUE عادي): إعادة بناء الخطة تُحيل
-- القديم بـ superseded_at ثم تُدخل أقساطاً جديدة بنفس أرقام no دون انتهاك — سيناريو 16.
CREATE UNIQUE INDEX IF NOT EXISTS ux_emp_penalty_installments_live
    ON employee_penalty_installments (penalty_id, no) WHERE superseded_at IS NULL;

COMMENT ON TABLE employee_penalty_installments IS
    'خطة تقسيط الجزاء — على نمط employee_advance_installments؛ superseded_at تاريخ إحلال الخطة بخطة أحدث (بلا حذف) — 0240.';

-- (3) إحلال لا حذف عند إعادة بناء خطة السلفة — 0240 (البند 10)
ALTER TABLE employee_advance_installments
    ADD COLUMN IF NOT EXISTS superseded_at timestamptz NULL;

COMMENT ON COLUMN employee_advance_installments.superseded_at IS
    'تاريخ إحلال الخطة بخطة أحدث (بلا حذف)؛ وكل قراءة للأقساط تشترط superseded_at IS NULL — 0240.';

-- القيد الفريد القائم من 0226 (UNIQUE (advance_id, no) بلا اسم، فاسمه المولَّد
-- employee_advance_installments_advance_id_no_key) يمنع إدخال أقساط جديدة بنفس
-- أرقام no بعد إحلال القديم؛ يُستبدل بفريد جزئي على الأقساط الحية فقط — سيناريو 16.
ALTER TABLE employee_advance_installments
    DROP CONSTRAINT IF EXISTS employee_advance_installments_advance_id_no_key;
CREATE UNIQUE INDEX IF NOT EXISTS ux_emp_adv_installments_live
    ON employee_advance_installments (advance_id, no) WHERE superseded_at IS NULL;

-- (4) تمييز صفوف استهلاك المحرك عن تسويات المستخدم اليدوية — 0240 (البند 2)
ALTER TABLE employee_advance_settlements
    ADD COLUMN IF NOT EXISTS origin varchar(12) NOT NULL DEFAULT 'manual';
ALTER TABLE employee_advance_settlements DROP CONSTRAINT IF EXISTS ck_emp_adv_settle_origin;
ALTER TABLE employee_advance_settlements ADD CONSTRAINT ck_emp_adv_settle_origin
    CHECK (origin IN ('manual', 'engine'));

CREATE UNIQUE INDEX IF NOT EXISTS ux_emp_adv_settle_engine_run_inst
    ON employee_advance_settlements (payroll_run_id, installment_id)
    WHERE origin = 'engine' AND installment_id IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_emp_adv_settle_engine_run_line
    ON employee_advance_settlements (payroll_run_id, source_line_id)
    WHERE origin = 'engine' AND installment_id IS NULL AND source_line_id IS NOT NULL;

COMMENT ON COLUMN employee_advance_settlements.origin IS
    'مصدر صف التسوية: manual (تسوية مستخدم — الافتراضي لكل الصفوف القائمة) أو engine (استهلاك تلقائي من محرك المرتب) — 0240.';

-- (5) بند خصم الجزاءات المزروع — 0240 (البند 6، بنفس نمط البند 3)
--     الصيغة كودها PENALTY_DEDUCTION_F ونصها PENALTY_DEDUCTION (الكود يختلف عن
--     النص عمداً: كود = نص كان يخلق تبعية دائرية في PayrollFormulaService.Validate).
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
    VALUES ('PENALTY_DEDUCTION_F', 'خصم الجزاء', 'PENALTY_DEDUCTION')
    ON CONFLICT (code) DO UPDATE
        SET name_ar = EXCLUDED.name_ar,
            expression = EXCLUDED.expression,
            version = payroll_formulas.version + 1;

    INSERT INTO payroll_items
        (code, name_ar, name_en, category_code, nature, account_id, is_variable,
         affects_net_salary, is_taxable, is_insurable, is_active)
    VALUES ('PENALTY_DEDUCTION', 'خصم الجزاء', 'Penalty deduction',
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
    VALUES (v_item_id, CURRENT_DATE, 'formula', 'PENALTY_DEDUCTION_F', true)
    ON CONFLICT (payroll_item_id, effective_from) DO NOTHING;
END
$$;
