-- زر «يخصم من موظف» في مصروفات التشغيل: مصروف علاجي خارجي آجل على
-- المورد (بلا خزينة، فلا أثر في أرصدة الخزائن) مربوط بسلفة الموظف التي
-- تحمّله عليه وتخصمه من مرتبه، فيظهر في مصروفات الشفت مرة واحدة بسطر
-- المصروف، وسلفة مصدرها حساب المصروف نفسه فلا تظهر ثانية في الشفت.
ALTER TABLE operating_expenses
    ADD COLUMN IF NOT EXISTS employee_advance_id uuid
        REFERENCES employee_advances(id);

CREATE INDEX IF NOT EXISTS ix_operating_expenses_employee_advance
    ON operating_expenses(employee_advance_id)
    WHERE employee_advance_id IS NOT NULL;
