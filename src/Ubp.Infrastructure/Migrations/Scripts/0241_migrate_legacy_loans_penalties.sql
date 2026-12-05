-- 0241 — ترحيل البيانات القديمة إلى الجداول الجديدة، لمرة واحدة (خطة الإصلاح 1، البند 11)
-- ---------------------------------------------------------------------------
-- أولاً: السلف اليدوية employee_loans → employee_advances + أقساطها.
-- ثانياً: التسجيلات المحاسبية القديمة المؤهلة → صفوف employee_penalties
--   (المصادر الثلاثة: employee_penalty / treasury_shortage / execution).
-- التحقق الصاخب داخل نفس المعاملة (عدّادات قبل/بعد + NOT EXISTS للمؤهل بلا مقابل):
-- أي اختلاف → RAISE EXCEPTION فتتراجع المعاملة كلها (لا نسخ ولا علامات).
-- الصفوف غير المؤهلة تُدرج في قائمة مراجعة عبر RAISE NOTICE — لا تُحذف ولا تُرحَّل.
-- ⚠️ لا حذف لأي صف في هذا الملف إطلاقاً — الحذف لاحقاً في ميجريشن 0242 منفصل،
--    بعد مراجعة مستر للبيانات المنقولة في الشاشة. قيود المحاسبة وسطورها لا تُمسّ أبداً.
-- تساهل عند غياب الافتراضي (قرار مستر 2026-12-05 — التطبيق يبدأ ويعمل عادياً بلا
-- ربط حسابات ترحيل، والرفض وقت التسجيل): إن لم يُضبط الحساب الافتراضي
-- employee_advances وكانت هناك سلف يدوية مؤهلة، تُتخطَّى خطوة ترحيل السلف فقط
-- (تبقى السلف كما هي بلا علامة ترحيل، وتُدرج في قائمة المراجعة) ويُستكمل باقي
-- الميجريشن — بلا RAISE — لأن charge_account_id في employee_advances غير قابل
-- لـ NULL فلا ترحيل بلا حساب؛ تُرحَّل السلف لاحقاً بعد الربط. فحوص العدّادات
-- الخاصة بالسلف تُتخطَّى مع الخطوة نفسها.

-- علامة الترحيل على السلفة اليدوية — مفتاح خطوة الحذف لاحقاً (0242).
ALTER TABLE employee_loans ADD COLUMN IF NOT EXISTS migrated_advance_id uuid
    REFERENCES employee_advances(id) ON DELETE SET NULL;

DO $$
DECLARE
    v_charge_account_id uuid;
    v_skip_loans boolean := false; -- true: بلا افتراضي employee_advances → تُتخطَّى خطوة ترحيل السلف فقط
    v_loans_eligible integer := 0;
    v_loans_expected_installments integer := 0;
    v_adv_inserted integer := 0;
    v_inst_inserted integer := 0;
    v_pen_eligible integer := 0;
    v_pen_inserted integer := 0;
    v_mismatch integer := 0;
    r record;
    v_advance_id uuid;
    v_amount numeric(18,2);
    v_per numeric(18,2);
    v_last numeric(18,2);
    v_n integer;
BEGIN
    -- حساب الشحن للسلف المُرحَّلة = الحساب الافتراضي employee_advances
    -- (نفس fallback في CreateAndPostAsync — EmployeeAdvanceRepository.cs:137-142).
    SELECT account_id INTO v_charge_account_id
    FROM posting_defaults
    WHERE setting_key = 'employee_advances' AND account_id IS NOT NULL;

    -- عدّاد «قبل»: السلف اليدوية المؤهلة (approved/active، رصيد > 0، موظف له فرع).
    SELECT COUNT(*), COALESCE(SUM(el.installments), 0)
      INTO v_loans_eligible, v_loans_expected_installments
    FROM employee_loans el
    JOIN employees e ON e.id = el.employee_id
    WHERE el.status IN ('approved', 'active')
      AND el.outstanding_balance > 0
      AND e.branch_id IS NOT NULL
      AND el.migrated_advance_id IS NULL;

    -- بلا افتراضي مضبوط وسلف مؤهلة: تُتخطَّى خطوة ترحيل السلف فقط (بلا RAISE) —
    -- السلف تبقى كما هي بلا علامة وتُدرج في قائمة المراجعة، ويُستكمل باقي الميجريشن
    -- حتى يبدأ التطبيق (قرار مستر 2026-12-05). charge_account_id غير قابل لـ NULL
    -- فلا ترحيل بلا حساب؛ تُرحَّل لاحقاً بعد الربط.
    IF v_loans_eligible > 0 AND v_charge_account_id IS NULL THEN
        v_skip_loans := true;
        RAISE NOTICE 'PAYROLL_FIX1_0241 skip: % سلفة يدوية مؤهلة لم تُرحَّل — لم يُضبط الحساب الافتراضي employee_advances في إعدادات الحسابات (posting_defaults). تبقى السلف كما هي بلا علامة ترحيل وتُرحَّل لاحقاً بعد الربط.',
            v_loans_eligible;
    END IF;

    -- أولاً — ترحيل السلف اليدوية المؤهلة (على نمط CreateAndPostAsync).
    -- تُتخطَّى الخطوة كلها إن كان الافتراضي غائباً (v_skip_loans).
    IF NOT v_skip_loans THEN
    FOR r IN
        SELECT el.id AS loan_id, el.employee_id, el.outstanding_balance,
               el.installments, el.created_at, e.branch_id
        FROM employee_loans el
        JOIN employees e ON e.id = el.employee_id
        WHERE el.status IN ('approved', 'active')
          AND el.outstanding_balance > 0
          AND e.branch_id IS NOT NULL
          AND el.migrated_advance_id IS NULL
        ORDER BY el.created_at, el.id
    LOOP
        -- amount عمود numeric(18,2) في employee_advances؛ والأقساط تُقسَّم من المبلغ
        -- المقرَّب نفسه فيبقى مجموعها مساوياً لمبلغ السلفة الجديدة تماماً.
        v_amount := r.outstanding_balance::numeric(18,2);

        INSERT INTO employee_advances
            (branch_id, doc_no, doc_date, employee_id, treasury_id, treasury_method_id,
             charge_account_id, amount, status, journal_entry_id, notes, created_at, created_by)
        VALUES (r.branch_id, NULL, r.created_at::date, r.employee_id, NULL, NULL,
                v_charge_account_id, v_amount, 'posted', NULL,
                'ترحيل سلفة يدوية ' || r.loan_id::text, r.created_at, NULL)
        RETURNING id INTO v_advance_id;
        v_adv_inserted := v_adv_inserted + 1;

        UPDATE employee_loans SET migrated_advance_id = v_advance_id
        WHERE id = r.loan_id;

        -- الأقساط: عددها = installments، قسط متساوٍ (تقريب نصف لأعلى، منزلتان)،
        -- والأخير يأخذ الباقي — نفس اصطلاح البند 10. أول استحقاق = شهر الإنشاء،
        -- ثم قسط كل شهر.
        v_per := ROUND(v_amount / r.installments, 2);
        v_last := v_amount - v_per * (r.installments - 1);
        FOR v_n IN 1 .. r.installments LOOP
            INSERT INTO employee_advance_installments
                (id, advance_id, no, due_date, amount, paid_amount, status)
            VALUES (gen_random_uuid(), v_advance_id, v_n,
                    (r.created_at::date + (v_n - 1) * INTERVAL '1 month')::date,
                    CASE WHEN v_n < r.installments THEN v_per ELSE v_last END,
                    0, 'open');
            v_inst_inserted := v_inst_inserted + 1;
        END LOOP;
    END LOOP;
    END IF; -- NOT v_skip_loans

    -- ثانياً — السطور المؤهلة للترحيل إلى employee_penalties (المصادر الثلاثة).
    -- سطور قيد posted فقط، debit > 0، وبلا صف جزاء يشير إلى source_line_id نفسه.
    CREATE TEMP TABLE _pen_eligible ON COMMIT DROP AS
    SELECT DISTINCT ON (line_id) *
    FROM (
        -- (1) جزاء موظف: سطر المدين يحمل employee_id → kind='manual'.
        --     debit_account_id = حساب السطر كما رُحِّل (الافتراضي employee_penalties
        --     أو حساب علاج الموظف كبديل — كما في CreatePenaltyAsync).
        SELECT l.id AS line_id, je.id AS entry_id, je.branch_id,
               je.reference AS doc_no, je.entry_date AS doc_date,
               l.employee_id AS employee_id,
               'manual'::varchar(20) AS kind,
               'employee_penalty'::varchar(40) AS source_type,
               l.account_id AS debit_account_id,
               (SELECT c.account_id FROM journal_entry_lines c
                WHERE c.entry_id = je.id AND c.credit > 0
                ORDER BY c.line_no LIMIT 1) AS credit_account_id,
               l.debit AS amount
        FROM journal_entry_lines l
        JOIN journal_entries je ON je.id = l.entry_id
        WHERE je.source_type = 'employee_penalty' AND je.status = 'posted'
          AND l.debit > 0 AND l.employee_id IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM employee_penalties p
                          WHERE p.source_line_id = l.id)
        UNION ALL
        -- (2) تسوية عجز خزينة: سطر المدين يحمل employee_id → kind='shortage'.
        --     debit_account_id = حساب السطر كما رُحِّل (الافتراضي employee_penalties)؛
        --     credit_account_id = حساب سطر الدائن (حساب عجز الخزينة كما رُحِّل).
        SELECT l.id AS line_id, je.id AS entry_id, je.branch_id,
               je.reference AS doc_no, je.entry_date AS doc_date,
               l.employee_id AS employee_id,
               'shortage'::varchar(20) AS kind,
               'treasury_shortage'::varchar(40) AS source_type,
               l.account_id AS debit_account_id,
               (SELECT c.account_id FROM journal_entry_lines c
                WHERE c.entry_id = je.id AND c.credit > 0
                ORDER BY c.line_no LIMIT 1) AS credit_account_id,
               l.debit AS amount
        FROM journal_entry_lines l
        JOIN journal_entries je ON je.id = l.entry_id
        WHERE je.source_type = 'treasury_shortage' AND je.status = 'posted'
          AND l.debit > 0 AND l.employee_id IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM employee_penalties p
                          WHERE p.source_line_id = l.id)
        UNION ALL
        -- (3) تنفيذ علاجي: سطر علاج مدين، والموظف يُستنتج من مستند المصدر
        --     (booking_execution_lines → booking_lines/bookings:
        --     COALESCE(assigned_employee_id, line employee_id) — نفس ترتيب
        --     ListLinkedPostingsAsync)، وحساب العلاج المحلَّل كما في
        --     BookingExecutionRepository.Execute.cs:66-68
        --     (COALESCE(resp.treatment_account_id, le.treatment_account_id,
        --     default employee_advances)).
        --     credit_account_id = سطر الدائن على حساب العميل (customer_id IS NOT NULL).
        --     استثناء: بند حجز له تنفيذ عكسي مرّحل (REVERSAL/posted) لا يُرحَّل.
        SELECT l.id AS line_id, je.id AS entry_id, je.branch_id,
               je.reference AS doc_no, je.entry_date AS doc_date,
               COALESCE(bk.assigned_employee_id, bl.employee_id) AS employee_id,
               'treatment'::varchar(20) AS kind,
               'execution'::varchar(40) AS source_type,
               l.account_id AS debit_account_id,
               COALESCE(
                   (SELECT c.account_id FROM journal_entry_lines c
                    WHERE c.entry_id = je.id AND c.credit > 0
                      AND c.customer_id IS NOT NULL
                    ORDER BY c.line_no LIMIT 1),
                   (SELECT c.account_id FROM journal_entry_lines c
                    WHERE c.entry_id = je.id AND c.credit > 0
                    ORDER BY c.line_no LIMIT 1)) AS credit_account_id,
               l.debit AS amount
        FROM journal_entry_lines l
        JOIN journal_entries je ON je.id = l.entry_id
        JOIN booking_execution_lines el ON el.id = je.source_id
        JOIN booking_lines bl ON bl.id = el.booking_line_id
        JOIN bookings bk ON bk.id = bl.booking_id
        LEFT JOIN employees resp ON resp.id = bk.assigned_employee_id
        LEFT JOIN employees le ON le.id = bl.employee_id
        WHERE je.source_type = 'execution' AND je.status = 'posted'
          AND bl.operation_type = 'treatment'
          AND l.debit > 0
          AND l.account_id = COALESCE(resp.treatment_account_id, le.treatment_account_id,
                (SELECT account_id FROM posting_defaults
                 WHERE setting_key = 'employee_advances' AND account_id IS NOT NULL))
          AND COALESCE(bk.assigned_employee_id, bl.employee_id) IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM employee_penalties p
                          WHERE p.source_line_id = l.id)
          AND NOT EXISTS (
              SELECT 1 FROM booking_execution_lines el2
              JOIN booking_executions be2 ON be2.id = el2.execution_id
              WHERE el2.booking_line_id = bl.id
                AND be2.execution_type = 'REVERSAL' AND be2.status = 'posted')
    ) u
    ORDER BY line_id;

    SELECT COUNT(*) INTO v_pen_eligible FROM _pen_eligible;

    INSERT INTO employee_penalties
        (branch_id, doc_no, doc_date, employee_id, kind, source_type, source_line_id,
         journal_entry_id, debit_account_id, credit_account_id, amount, notes)
    SELECT branch_id, doc_no, doc_date, employee_id, kind, source_type, line_id,
           entry_id, debit_account_id, credit_account_id, amount,
           'ترحيل من قيد ' || COALESCE(doc_no, entry_id::text)
    FROM _pen_eligible;
    GET DIAGNOSTICS v_pen_inserted = ROW_COUNT;

    -- قائمة المراجعة (RAISE NOTICE — لا حذف ولا ترحيل لغير المؤهل):
    -- (أ) سلف يدوية غير مؤهلة.
    FOR r IN
        SELECT el.id AS loan_id,
               CASE WHEN v_skip_loans
                         AND el.status IN ('approved', 'active')
                         AND el.outstanding_balance > 0
                         AND e.branch_id IS NOT NULL
                         THEN 'بلا حساب شحن مضبوط (employee_advances) — لم تُرحَّل؛ تُرحَّل لاحقاً بعد الربط'
                    WHEN el.status NOT IN ('approved', 'active')
                         THEN 'الحالة ' || el.status || ' (ليست approved/active)'
                    WHEN el.outstanding_balance <= 0
                         THEN 'الرصيد صفر أو سالب (' || el.outstanding_balance::text || ')'
                    WHEN e.branch_id IS NULL
                         THEN 'الموظف بلا فرع'
                    ELSE 'غير مؤهلة' END AS reason
        FROM employee_loans el
        JOIN employees e ON e.id = el.employee_id
        WHERE el.migrated_advance_id IS NULL
          AND (NOT (el.status IN ('approved', 'active')
                   AND el.outstanding_balance > 0
                   AND e.branch_id IS NOT NULL)
               OR v_skip_loans)
        ORDER BY el.created_at, el.id
    LOOP
        RAISE NOTICE 'PAYROLL_FIX1_0241 review: السلفة اليدوية % لم تُرحَّل — % (تبقى كما هي ولا تُحذف)',
            r.loan_id, r.reason;
    END LOOP;

    -- (ب) سطور جزاء/عجز (employee_penalty / treasury_shortage) غير مؤهلة.
    FOR r IN
        SELECT l.id AS line_id, je.id AS entry_id, je.source_type, je.status,
               CASE WHEN je.status <> 'posted'
                         THEN 'القيد غير مرحّل (' || je.status || ')'
                    WHEN l.employee_id IS NULL
                         THEN 'سطر المدين بلا موظف'
                    WHEN EXISTS (SELECT 1 FROM employee_penalties p
                                 WHERE p.source_line_id = l.id)
                         THEN 'سبق ترحيله (له صف جزاء)'
                    ELSE 'غير مؤهل' END AS reason
        FROM journal_entry_lines l
        JOIN journal_entries je ON je.id = l.entry_id
        WHERE je.source_type IN ('employee_penalty', 'treasury_shortage')
          AND l.debit > 0
          AND NOT EXISTS (SELECT 1 FROM _pen_eligible e WHERE e.line_id = l.id)
        ORDER BY je.entry_date, je.id, l.line_no
    LOOP
        RAISE NOTICE 'PAYROLL_FIX1_0241 review: سطر القيد % (قيد %، مصدر %) لم يُرحَّل إلى الجزاءات — % (يبقى في «التسجيلات المربوطة» للتسوية اليدوية)',
            r.line_id, r.entry_id, r.source_type, r.reason;
    END LOOP;

    -- (ج) سطور علاج تنفيذية غير مؤهلة (بلا موظف يُستنتج / تنفيذ معكوس / قيد غير مرحّل).
    FOR r IN
        SELECT l.id AS line_id, je.id AS entry_id, je.status,
               CASE WHEN je.status <> 'posted'
                         THEN 'القيد غير مرحّل (' || je.status || ')'
                    WHEN COALESCE(bk.assigned_employee_id, bl.employee_id) IS NULL
                         THEN 'لا موظف يُستنتج من مستند المصدر'
                    WHEN EXISTS (
                         SELECT 1 FROM booking_execution_lines el2
                         JOIN booking_executions be2 ON be2.id = el2.execution_id
                         WHERE el2.booking_line_id = bl.id
                           AND be2.execution_type = 'REVERSAL' AND be2.status = 'posted')
                         THEN 'لبند الحجز تنفيذ عكسي مرّحل (القيد الأصلي أُلغي)'
                    WHEN EXISTS (SELECT 1 FROM employee_penalties p
                                 WHERE p.source_line_id = l.id)
                         THEN 'سبق ترحيله (له صف جزاء)'
                    ELSE 'غير مؤهل' END AS reason
        FROM journal_entry_lines l
        JOIN journal_entries je ON je.id = l.entry_id
        JOIN booking_execution_lines el ON el.id = je.source_id
        JOIN booking_lines bl ON bl.id = el.booking_line_id
        JOIN bookings bk ON bk.id = bl.booking_id
        LEFT JOIN employees resp ON resp.id = bk.assigned_employee_id
        LEFT JOIN employees le ON le.id = bl.employee_id
        WHERE je.source_type = 'execution'
          AND bl.operation_type = 'treatment'
          AND l.debit > 0
          AND l.account_id = COALESCE(resp.treatment_account_id, le.treatment_account_id,
                (SELECT account_id FROM posting_defaults
                 WHERE setting_key = 'employee_advances' AND account_id IS NOT NULL))
          AND NOT EXISTS (SELECT 1 FROM _pen_eligible e WHERE e.line_id = l.id)
        ORDER BY je.entry_date, je.id, l.line_no
    LOOP
        RAISE NOTICE 'PAYROLL_FIX1_0241 review: سطر العلاج % (قيد تنفيذ %) لم يُرحَّل إلى الجزاءات — % (يبقى في «التسجيلات المربوطة» للتسوية اليدوية)',
            r.line_id, r.entry_id, r.reason;
    END LOOP;

    -- (د) العجز التلقائي للشفت (cash_shift — سطوره بلا employee_id، فلا موظف يُسند إليه).
    FOR r IN
        SELECT l.id AS line_id, je.id AS entry_id, l.debit AS amount
        FROM journal_entry_lines l
        JOIN journal_entries je ON je.id = l.entry_id
        WHERE je.source_type = 'cash_shift' AND je.status = 'posted' AND l.debit > 0
          AND l.account_id IN (
              SELECT account_id FROM posting_defaults
              WHERE setting_key IN ('employee_penalties', 'employee_advances', 'cash_over_short')
                AND account_id IS NOT NULL
              UNION
              SELECT over_short_account_id FROM treasuries
              WHERE over_short_account_id IS NOT NULL)
        ORDER BY je.entry_date, je.id, l.line_no
    LOOP
        RAISE NOTICE 'PAYROLL_FIX1_0241 review: سطر عجز شفت تلقائي % (قيد %، مبلغ %) لم يُرحَّل — بلا موظف مسند؛ يُسند لاحقاً من حوار «تسوية عجز» بمصدر «عجز شفت» (يبقى في «التسجيلات المربوطة»)',
            r.line_id, r.entry_id, r.amount;
    END LOOP;

    -- (هـ) تسويات عدّاد الأجهزة (meter_adjustment — ليست جزاءً).
    FOR r IN
        SELECT l.id AS line_id, je.id AS entry_id, l.debit AS amount
        FROM journal_entry_lines l
        JOIN journal_entries je ON je.id = l.entry_id
        WHERE je.source_type = 'meter_adjustment' AND l.debit > 0
        ORDER BY je.entry_date, je.id, l.line_no
    LOOP
        RAISE NOTICE 'PAYROLL_FIX1_0241 review: سطر تسوية عدّاد % (قيد %، مبلغ %) لم يُرحَّل — تسوية العداد ليست جزاءً (تبقى في «التسجيلات المربوطة» للتسوية اليدوية)',
            r.line_id, r.entry_id, r.amount;
    END LOOP;

    -- التحقق الصاخب قبل الحذف (داخل نفس المعاملة — أي اختلاف يتراجع بكل شيء):
    -- فحوص السلف (1) و(2) و(4) و(5) تُتخطَّى عند تخطّي خطوة ترحيل السلف (v_skip_loans)؛
    -- فحص (3) يمرّ تلقائياً حينها (لا سلف معلَّمة). فحوص الجزاءات (6)–(8) تسري دائماً.
    -- (1) عدد السلف المنقولة = عدد السلف المؤهلة.
    IF NOT v_skip_loans THEN
    IF v_adv_inserted <> v_loans_eligible THEN
        RAISE EXCEPTION 'PAYROLL_FIX1_0241: عدد السلف المنقولة (%) <> عدد السلف اليدوية المؤهلة (%) — تراجعت المعاملة كلها.',
            v_adv_inserted, v_loans_eligible;
    END IF;
    -- (2) عدد الأقساط المنقولة = مجموع installments المؤهلة.
    IF v_inst_inserted <> v_loans_expected_installments THEN
        RAISE EXCEPTION 'PAYROLL_FIX1_0241: عدد الأقساط المنقولة (%) <> مجموع أقساط السلف المؤهلة (%) — تراجعت المعاملة كلها.',
            v_inst_inserted, v_loans_expected_installments;
    END IF;
    END IF; -- NOT v_skip_loans
    -- (3) كل سلفة معلَّمة يطابقها صف جديد بنفس الموظف والمبلغ.
    SELECT COUNT(*) INTO v_mismatch
    FROM employee_loans el
    WHERE el.migrated_advance_id IS NOT NULL
      AND NOT EXISTS (
          SELECT 1 FROM employee_advances a
          WHERE a.id = el.migrated_advance_id
            AND a.employee_id = el.employee_id
            AND a.amount = el.outstanding_balance::numeric(18,2));
    IF v_mismatch > 0 THEN
        RAISE EXCEPTION 'PAYROLL_FIX1_0241: % سلفة معلَّمة بلا صف جديد مطابق (نفس الموظف والمبلغ) — تراجعت المعاملة كلها.', v_mismatch;
    END IF;
    -- (4) لا صف مؤهل بلا مقابل (NOT EXISTS).
    IF NOT v_skip_loans THEN
    SELECT COUNT(*) INTO v_mismatch
    FROM employee_loans el
    JOIN employees e ON e.id = el.employee_id
    WHERE el.migrated_advance_id IS NULL
      AND el.status IN ('approved', 'active')
      AND el.outstanding_balance > 0
      AND e.branch_id IS NOT NULL;
    IF v_mismatch > 0 THEN
        RAISE EXCEPTION 'PAYROLL_FIX1_0241: % سلفة يدوية مؤهلة بلا سلفة جديدة مقابلة — تراجعت المعاملة كلها.', v_mismatch;
    END IF;
    -- (5) عدد أقساط السلف الجديدة (غير المُحالة) = مجموع installments المؤهلة.
    SELECT COUNT(*) INTO v_mismatch
    FROM employee_advance_installments i
    WHERE i.advance_id IN (SELECT migrated_advance_id FROM employee_loans
                           WHERE migrated_advance_id IS NOT NULL)
      AND i.superseded_at IS NULL;
    IF v_mismatch <> v_loans_expected_installments THEN
        RAISE EXCEPTION 'PAYROLL_FIX1_0241: عدد أقساط السلف الجديدة (%) <> مجموع أقساط السلف المؤهلة (%) — تراجعت المعاملة كلها.',
            v_mismatch, v_loans_expected_installments;
    END IF;
    END IF; -- NOT v_skip_loans
    -- (6) عدد صفوف الجزاءات المنقولة = عدد السطور المؤهلة.
    IF v_pen_inserted <> v_pen_eligible THEN
        RAISE EXCEPTION 'PAYROLL_FIX1_0241: عدد صفوف الجزاءات المنقولة (%) <> عدد السطور المؤهلة (%) — تراجعت المعاملة كلها.',
            v_pen_inserted, v_pen_eligible;
    END IF;
    -- (7) لا سطر مؤهل بلا صف جزاء مقابل (NOT EXISTS).
    SELECT COUNT(*) INTO v_mismatch
    FROM _pen_eligible e
    WHERE NOT EXISTS (SELECT 1 FROM employee_penalties p
                      WHERE p.source_line_id = e.line_id);
    IF v_mismatch > 0 THEN
        RAISE EXCEPTION 'PAYROLL_FIX1_0241: % سطر مؤهل بلا صف جزاء مقابل — تراجعت المعاملة كلها.', v_mismatch;
    END IF;
    -- (8) لا صف جزاء مكرر على نفس السطر.
    SELECT COUNT(*) INTO v_mismatch
    FROM (SELECT source_line_id FROM employee_penalties
          WHERE source_line_id IN (SELECT line_id FROM _pen_eligible)
          GROUP BY source_line_id HAVING COUNT(*) > 1) d;
    IF v_mismatch > 0 THEN
        RAISE EXCEPTION 'PAYROLL_FIX1_0241: % سطر له أكثر من صف جزاء — تراجعت المعاملة كلها.', v_mismatch;
    END IF;

    RAISE NOTICE 'PAYROLL_FIX1_0241 done: سلف منقولة % (أقساط %)، صفوف جزاءات منقولة % — الصفوف القديمة باقية كما هي حتى ميجريشن 0242.',
        v_adv_inserted, v_inst_inserted, v_pen_inserted;
END
$$;
