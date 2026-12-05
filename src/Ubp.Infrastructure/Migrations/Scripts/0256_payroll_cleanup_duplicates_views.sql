-- 0256 — إصلاحات نظافة المرتبات (بند 2): توحيد المخطط المكرر + إعادة تعريف فيوهات 0173
-- ---------------------------------------------------------------------------
-- القاعدة: لا حذف بيانات، ولا إعادة تسمية سكربتات مطبَّقة، ولا تحرير سكربتات قديمة —
-- كل الإصلاح هنا فقط. الحقائق المثبتة من الكود قبل كتابة هذا الميجريشن:
--
-- (أ) التكرارات غير الضارة (تُترك كما هي، موثقة هنا لا أكثر):
--   - 0109 ×2: اسمان مختلفان لسكربتين مختلفين — bootstrap ينشئ purchase_returns
--     (لأن 0109 الأصلي يعدّل جدولين لا ينشئهما أحد)، ثم alter يضيف ربط المصروفات.
--     الترتيب الأبجدي يضمن الإنشاء قبل التعديل. مقصود (تعليق 0211).
--   - 0121 ×2 و0122 ×2: أرقام مكررة لكن أسماء وجداول مختلفة تماماً (groups مقابل
--     posting_payments، وdata_sources مقابل migration_reconciliation) — DbUp
--     يتتبع بالاسم لا بالرقم، وكلاهما يعمل.
--   - 0116 مقابل 0122: 0116 أنشأ الجداول أولاً؛ CREATE TABLE IF NOT EXISTS في 0122
--     لم ينفَّذ. العمود المرجعي في الكود هو source_snapshot_id (0116) — يقرأه
--     PayrollConfigurationRepository.ListSourceAllocationsAsync ويفهرسه 0223 —
--     أما snapshot_id في 0122 فلم يُنشأ أبداً ولا يقرأه أي كود؛ فلا عمود مكرر
--     يُضاف هنا: الاسم المرجعي الوحيد هو source_snapshot_id.
--   - 0118 مقابل 0124: 0124 لم ينفَّذ إنشاؤه (IF NOT EXISTS)؛ أثره الوحيد فهرسان
--     فريدان (ux_attendance_daily, ux_loan_transactions_key) يطابقان قيود 0118.
--   - 0117 مقابل 0123: 0123 لم ينفَّذ إنشاؤه؛ أثره جداول payroll_variables /
--     payroll_variable_values + فهارس. التعارض الوحيد: payroll_overrides.employee_id
--     بـ ON DELETE RESTRICT (0117، المطبَّق فعلاً) مقابل SET NULL (0123، لم يُطبَّق)
--     — المرجعي هو RESTRICT: لا كود يقرأ الجدول، وRESTRICT يطابق نمط كل مراجع
--     الموظفين في المخطط (حذف موظف له تجاوز يجب أن يُمنع لا أن يُفرَّغ بصمت).
--   - 0134: جدولا payroll_posting_batches وpayroll_payment_batches مستقلان بلا
--     أي قارئ في الكود — يُتركان (إنشاء بلا أثر)؛ أما أعمدة 0134 اليتيمة على
--     جداول 0121 فتُزال في (ب) أدناه لأنها تكسر الإدخال.
--
-- (ب) الأعمدة اليتيمة من 0134 (تكسر الإدخال لا مجرد زائدة):
--   - payroll_journal_links.posting_batch_id: NOT NULL بلا قيمة افتراضية — أي
--     INSERT بالشكل المرجعي (0121: payroll_run_id/journal_entry_id/posting_type/
--     status، كما في PayrollRunRepository.SaveJournalLinkAsync) يفشل بانتهاك
--     NOT NULL على قاعدة نظيفة، والـ ALTER نفسه يفشل على قاعدة فيها صفوف.
--   - payroll_payments.run_id: NOT NULL بلا افتراضي — نفس الكسر لـ
--     PayrollRunRepository.AddPaymentAsync (يُدخل payroll_run_id لا run_id).
--   - payroll_payments.payment_status: نسخة مكررة من status بلا أي قارئ في الكود
--     (القيد ck_payroll_payment_status من 0178 يسقط مع العمود تلقائياً).
--   لا كود ولا ميجريشن لاحق يقرأ أياً منها — الإزالة آمنة.
--
-- (ج) فيوهات 0173: حراس 0173 تشترط payroll_run_employees الذي لم يُنشأ إلا في
--     0206، فالفيوهات الثلاثة لم تُنشأ أبداً (السكربت نفسه ينجح بصمت)؛ هنا
--     تُعاد تعريفها بأعمدة موجودة فعلاً:
--   - الراتب من العقود (employee_contracts.gross_salary/insurable_salary — آخر
--     عقد سارٍ) لا من الملف (payroll_employee_profiles بلا هذين العمودين).
--   - رصيد القرض من employee_loans.outstanding_balance لا من
--     employee_loan_installments (بلا هذا العمود).
--   - لا company_id: لا employees.company_id ولا payroll_runs.company_id ولا
--     جدول companies أصلاً في المخطط — أُسقطت المقارنة بالشركة؛ وآخر دورة معتمدة
--     للموظف تُؤخذ من مشاركته فيها مباشرة، وrun_code غير موجود في payroll_runs
--     فتُعاد بصيغة معرّف الدورة نصاً.
--   - فيو الأقسام يُبنى على الربط الفعلي employee_cost_centers (لا
--     employees.cost_center_id ولا cost_centers.company_id)؛ ولا مفهوم «رئيس
--     قسم» في المخطط فالعمود NULL، وعدد الدورات المعتمدة إجمالي النظام (لا دورات
--     لكل مركز في المخطط).
--   - فيو الشركة payroll_company_overview لا يمكن إنشاؤه إطلاقاً: لا جدول
--     companies — يُحذف إن وُجدت نسخة يدوية قديمة منه، ويُوثَّق السبب هنا.
--   - لا كود يقرأ أياً من هذه الفيوهات (تحقق 2026-12-05).

-- (ب) إزالة الأعمدة اليتيمة من 0134 -----------------------------------------
ALTER TABLE IF EXISTS payroll_journal_links
    DROP COLUMN IF EXISTS posting_batch_id;
DROP INDEX IF EXISTS ix_payroll_journal_links_batch;

ALTER TABLE IF EXISTS payroll_payments
    DROP COLUMN IF EXISTS run_id;
ALTER TABLE IF EXISTS payroll_payments
    DROP COLUMN IF EXISTS payment_status;
DROP INDEX IF EXISTS ix_payroll_payments_run;
DROP INDEX IF EXISTS ix_payroll_payments_status;

-- (ج) إعادة تعريف فيو ملخص الموظف -------------------------------------------
CREATE OR REPLACE VIEW payroll_employee_full_summary AS
SELECT
    e.id AS employee_id,
    e.name_ar,
    e.name_en,
    NULL::varchar AS national_id,
    (SELECT ec.gross_salary FROM employee_contracts ec
      WHERE ec.employee_id = e.id
        AND ec.effective_from <= CURRENT_DATE
        AND (ec.effective_to IS NULL OR ec.effective_to >= CURRENT_DATE)
      ORDER BY ec.effective_from DESC LIMIT 1) AS gross_salary,
    (SELECT ec.insurable_salary FROM employee_contracts ec
      WHERE ec.employee_id = e.id
        AND ec.effective_from <= CURRENT_DATE
        AND (ec.effective_to IS NULL OR ec.effective_to >= CURRENT_DATE)
      ORDER BY ec.effective_from DESC LIMIT 1) AS insurable_salary,
    pe.work_permit_status,
    pe.tax_treatment_code,
    pe.insurance_status_code,
    pe.nationality_code,
    pe.non_working_wives,
    pe.dependents,
    (SELECT COALESCE(SUM(rl.amount), 0) FROM payroll_run_lines rl
      JOIN payroll_run_employees pre ON rl.run_employee_id = pre.id
      JOIN payroll_runs pr ON pre.run_id = pr.id
      WHERE pre.employee_id = e.id AND pr.status = 'approved'
        AND rl.payroll_item_id IN (SELECT id FROM payroll_items WHERE is_variable = true)
    ) AS total_variable_earnings,
    (SELECT COALESCE(SUM(rl.amount), 0) FROM payroll_run_lines rl
      JOIN payroll_run_employees pre2 ON rl.run_employee_id = pre2.id
      JOIN payroll_runs pr2 ON pre2.run_id = pr2.id
      WHERE pre2.employee_id = e.id AND pr2.status = 'approved'
        AND rl.payroll_item_id IN (SELECT id FROM payroll_items
                                   WHERE is_taxable = true OR is_insurable = true)
    ) AS total_deductions,
    (SELECT COALESCE(SUM(rl.amount), 0) FROM payroll_run_lines rl
      JOIN payroll_run_employees pre3 ON rl.run_employee_id = pre3.id
      JOIN payroll_runs pr3 ON pre3.run_id = pr3.id
      WHERE pre3.employee_id = e.id AND pr3.status = 'approved'
    ) AS latest_net_salary,
    (SELECT pr4.id::text FROM payroll_runs pr4
      WHERE pr4.status = 'approved'
        AND EXISTS (SELECT 1 FROM payroll_run_employees pre4
                    WHERE pre4.run_id = pr4.id AND pre4.employee_id = e.id)
      ORDER BY pr4.created_at DESC LIMIT 1) AS latest_approved_run,
    (SELECT COALESCE(SUM(lr.days), 0) FROM leave_requests lr
      WHERE lr.employee_id = e.id AND lr.status = 'approved'
        AND lr.from_date >= DATE_TRUNC('year', CURRENT_DATE)
    ) AS leaves_taken_this_year,
    (SELECT COALESCE(SUM(el.outstanding_balance), 0) FROM employee_loans el
      WHERE el.employee_id = e.id AND el.status = 'active'
    ) AS outstanding_loans
FROM employees e
JOIN payroll_employee_profiles pe ON e.id = pe.employee_id;

-- (ج) إعادة تعريف فيو ملخص الأقسام -------------------------------------------
CREATE OR REPLACE VIEW payroll_department_summary AS
SELECT
    c.name_ar AS cost_center_name,
    c.name_en AS cost_center_name_en,
    NULL::varchar AS department_head,
    NULL::varchar AS department_head_en,
    COUNT(DISTINCT ecc.employee_id) AS employee_count,
    COALESCE(SUM(ct.gross_salary), 0) AS total_gross_salary,
    COALESCE(AVG(ct.gross_salary), 0) AS average_gross_salary,
    (SELECT COUNT(*) FROM payroll_runs pr WHERE pr.status = 'approved')
        AS approved_runs_count
FROM cost_centers c
LEFT JOIN (
    SELECT DISTINCT employee_id, cost_center_id
    FROM employee_cost_centers
    WHERE effective_from <= CURRENT_DATE
      AND (effective_to IS NULL OR effective_to >= CURRENT_DATE)
) ecc ON ecc.cost_center_id = c.id
LEFT JOIN LATERAL (
    SELECT ec.gross_salary FROM employee_contracts ec
    WHERE ec.employee_id = ecc.employee_id
      AND ec.effective_from <= CURRENT_DATE
      AND (ec.effective_to IS NULL OR ec.effective_to >= CURRENT_DATE)
    ORDER BY ec.effective_from DESC LIMIT 1
) ct ON true
GROUP BY c.id, c.name_ar, c.name_en;

-- (ج) فيو الشركة: لا جدول companies في المخطط إطلاقاً — لا يمكن إنشاؤه؛
--     تُزال أي نسخة يدوية قديمة حتى لا يبقى فيو مكسور باسم معروف.
DROP VIEW IF EXISTS payroll_company_overview;
