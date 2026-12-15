-- 0305 — سد ثقوب فحوصات وملاحظات المرتبات:
--   * خمسة فحوصات جديدة معطّلة افتراضياً كالبقية، تفعيلها وشدّتها
--     وحدودها من شاشة «فحوصات ومخرجات المرتبات»: أيام حضور غير
--     معتمدة تدخل الحساب، تسوية معتمدة لم تدخل الدورة (بندها غير
--     مفعّل أو تاريخها بعد لحظة القطع)، وحدات عدّاد غير مرحّلة،
--     تنفيذ على صنف له قاعدة عمولة بلا سطر عمولة، وسجلات معتمدة
--     أو معلّقة لا تغطيها أي دورة مرتبات.
--   * «حضور بلا تنفيذ» صارت نسبة: الحد الثاني = أيام حضور لكل تنفيذ
--     قبل التنبيه (الافتراضي 5 إن لم يُضبط)، فعملية واحدة لا تغطي
--     شهر حضور كاملاً بصمت.

INSERT INTO payroll_check_rules
    (check_code, phase, threshold_value, threshold_value2, applies_to) VALUES
    ('unapproved_attendance_days', 'pre_approval', NULL, NULL, 'all_active'),
    ('approved_adjustment_not_applied', 'pre_approval', NULL, NULL, 'all_active'),
    ('unposted_meter_units', 'pre_approval', NULL, NULL, 'executors'),
    ('execution_rule_without_commission_entry', 'pre_approval', NULL, NULL, 'executors'),
    ('records_without_covering_run', 'pre_approval', NULL, NULL, 'all_active')
ON CONFLICT (check_code) DO NOTHING;

UPDATE payroll_check_rules
SET threshold_value2 = 5
WHERE check_code = 'attendance_without_execution'
  AND threshold_value2 IS NULL;
