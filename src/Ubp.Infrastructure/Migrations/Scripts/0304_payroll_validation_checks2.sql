-- 0304 — تحققات مرتبات إضافية وملاحظات دورة واضحة بلغتين:
--   * message_en على payroll_run_issues: كل ملاحظة تُكتب بعربي واضح في
--     message وبإنجليزي واضح في message_en، والعرض حسب لغة الواجهة.
--     الصفوف القديمة تبقى message_en فارغة فيُعرض نصها القائم كما هو.
--   * 14 قاعدة فحص جديدة في payroll_check_rules معطّلة افتراضياً كلها:
--     التفعيل والشدّة والحدّان ونطاق التطبيق من شاشة «فحوصات ومخرجات
--     المرتبات» كما الفحوصات القائمة، فلا يتغير أي سلوك حتى التفعيل.
--     بذور الحدود قيم أولية قابلة للتعديل من الشاشة لا قيم مكودة.

ALTER TABLE payroll_run_issues
    ADD COLUMN IF NOT EXISTS message_en text;
COMMENT ON COLUMN payroll_run_issues.message_en IS
    'نص الملاحظة بالإنجليزية الواضحة؛ message بالعربية، والعرض بلغة الواجهة (0304).';

INSERT INTO payroll_check_rules
    (check_code, phase, threshold_value, threshold_value2, applies_to) VALUES
    ('net_change_vs_previous', 'pre_approval', 25, 0, 'all_active'),
    ('zero_pay_with_activity', 'pre_approval', NULL, NULL, 'all_active'),
    ('abnormal_day_hours', 'pre_approval', 13, NULL, 'all_active'),
    ('executed_session_without_commission', 'pre_approval', NULL, NULL, 'executors'),
    ('two_commission_items_same_category', 'pre_approval', NULL, NULL, 'executors'),
    ('duplicate_employee_record', 'pre_approval', NULL, NULL, 'all_active'),
    ('approved_adjustment_without_item', 'pre_approval', NULL, NULL, 'all_active'),
    ('adjustment_in_multiple_runs', 'pre_approval', NULL, NULL, 'all_active'),
    ('commission_on_uncollected_revenue', 'pre_approval', 0, NULL, 'executors'),
    ('commission_over_cap', 'pre_approval', 0, NULL, 'executors'),
    ('due_loan_installment_not_in_run', 'pre_approval', NULL, NULL, 'all_active'),
    ('hourly_employee_missing_rate_or_hours', 'pre_approval', NULL, NULL, 'all_active'),
    ('result_lines_total_mismatch', 'pre_approval', 0.01, NULL, 'all_active'),
    ('unapproved_drafts_affecting_payroll', 'pre_approval', 0, NULL, 'all_active')
ON CONFLICT (check_code) DO NOTHING;
