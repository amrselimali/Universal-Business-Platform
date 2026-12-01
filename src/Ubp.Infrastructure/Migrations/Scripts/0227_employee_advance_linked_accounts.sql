-- 0227: حسابات مربوطة إضافية لشاشة سلف وقروض الموظفين — 0227
--
-- المشكلة: الشاشة كانت تسحب حساب سلف الموظفين العام (مفتاح واحد) + حساب العلاج من ملف الموظف فقط،
-- فأي حركة على حساب سلف/علاج آخر لا تظهر. هذا الجدول يسمح بربط **أي عدد** من الحسابات،
-- ويسمح بتحديد **موظف لكل حساب** (يظهر اسمه في الشاشة ويُستخدم في التسوية)،
-- وأولوية الربط اليدوي أعلى من ربط ملف الموظف.

CREATE TABLE IF NOT EXISTS employee_advance_linked_accounts (
    id          uuid        PRIMARY KEY,
    account_id  uuid        NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    employee_id uuid        NULL REFERENCES employees(id) ON DELETE SET NULL,
    kind        varchar(20) NOT NULL DEFAULT 'advance'
                            CHECK (kind IN ('advance', 'treatment')),
    notes       varchar(200) NULL,
    created_by  uuid        NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_emp_adv_linked_account UNIQUE NULLS NOT DISTINCT (account_id, employee_id)
);

CREATE INDEX IF NOT EXISTS ix_emp_adv_linked_account ON employee_advance_linked_accounts (account_id);
CREATE INDEX IF NOT EXISTS ix_emp_adv_linked_employee ON employee_advance_linked_accounts (employee_id)
    WHERE employee_id IS NOT NULL;
