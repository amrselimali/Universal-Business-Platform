-- 0369 — حساب مصروف زر «يخصم من موظف» من ربط حسابات الترحيل في
-- الإعدادات، لا اختيارًا حرًا في سطر التسجيل.
INSERT INTO posting_default_types
    (key, module, party_type, is_required, sort_order, label_ar, label_en)
VALUES
    ('employee_deduction_expense', 'expenses', NULL, false, 502,
     'حساب مصروف يخصم من موظف',
     'Deduct-from-employee expense account')
ON CONFLICT (key) DO NOTHING;
