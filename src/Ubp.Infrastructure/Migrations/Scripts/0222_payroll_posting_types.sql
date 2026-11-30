-- 0222 — أنواع الحسابات الافتراضية لترحيل المرتبات
-- PayrollPostingService يطلب مفاتيح payroll_* (PostingKeys)، لكنها لم تُضف إلى posting_default_types،
-- فلا تظهر في «إعدادات الحسابات» ولا يمكن ضبطها، ويفشل ترحيل دورة المرتبات.
INSERT INTO posting_default_types (key, module, party_type, is_required, sort_order, label_ar, label_en)
VALUES
    ('payroll_salary_expense',     'payroll', NULL, true,  500, 'مصروف الرواتب والأجور',            'Salaries expense'),
    ('payroll_payable',            'payroll', NULL, true,  510, 'رواتب مستحقة (صافي المرتبات)',      'Salaries payable'),
    ('payroll_tax_payable',        'payroll', NULL, false, 520, 'ضريبة كسب العمل المستقطعة',         'Withheld income tax payable'),
    ('payroll_insurance_payable',  'payroll', NULL, false, 530, 'تأمينات مستحقة (حصة الموظف)',        'Social insurance payable (employee share)'),
    ('payroll_deductions_payable', 'payroll', NULL, false, 540, 'خصومات أخرى مستحقة',                'Other deductions payable'),
    ('payroll_employer_expense',   'payroll', NULL, false, 550, 'مصروف مساهمات صاحب العمل',          'Employer contributions expense'),
    ('payroll_employer_payable',   'payroll', NULL, false, 560, 'مساهمات صاحب العمل المستحقة',       'Employer contributions payable')
ON CONFLICT (key) DO NOTHING;
