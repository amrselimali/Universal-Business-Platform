-- 0234 — حساب جزاءات الموظفين المربوط في إعدادات الحسابات + إسناد سطر القيد للموظف
ALTER TABLE journal_entry_lines ADD COLUMN IF NOT EXISTS employee_id uuid
    REFERENCES employees(id) ON DELETE SET NULL;
CREATE INDEX IF NOT EXISTS ix_journal_entry_lines_employee
    ON journal_entry_lines (employee_id) WHERE employee_id IS NOT NULL;

INSERT INTO posting_default_types
    (key, module, party_type, is_required, sort_order, label_ar, label_en)
VALUES
    ('employee_penalties', 'expenses', NULL, false, 495,
     'حساب جزاءات الموظفين', 'Employee penalties account')
ON CONFLICT (key) DO NOTHING;
