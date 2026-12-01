-- 0226: تسويات سلف وقروض الموظفين + خطة الأقساط + التقاط التسجيلات الجديدة — 0226
--
-- 1) employee_advance_settlements: تسوية (تحصيل/خصم/مرتب) مقابل سلفة محددة أو مقابل تسجيل
--    محاسبي على حساب الموظف المربوط (حساب تحميل الجلسة العلاجية أو حساب سلف الموظفين العام).
-- 2) employee_advance_installments: خطة تقسيط السلفة (تُسوّى أقساطها نقدًا أو ضمن المرتب).

CREATE TABLE IF NOT EXISTS employee_advance_settlements (
    id                uuid          PRIMARY KEY,
    doc_no            varchar(40)   NOT NULL,
    branch_id         uuid          NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    employee_id       uuid          NULL REFERENCES employees(id) ON DELETE RESTRICT,
    advance_id        uuid          NULL REFERENCES employee_advances(id) ON DELETE CASCADE,
    source_line_id    uuid          NULL REFERENCES journal_entry_lines(id) ON DELETE SET NULL,
    installment_id    uuid          NULL,
    settle_date       date          NOT NULL,
    amount            numeric(18,4) NOT NULL CHECK (amount > 0),
    method            varchar(20)   NOT NULL CHECK (method IN ('cash','account','payroll')),
    treasury_id       uuid          NULL REFERENCES treasuries(id) ON DELETE RESTRICT,
    offset_account_id uuid          NOT NULL REFERENCES accounts(id) ON DELETE RESTRICT,
    credit_account_id uuid          NOT NULL REFERENCES accounts(id) ON DELETE RESTRICT,
    payroll_run_id    uuid          NULL,
    journal_entry_id  uuid          NULL,
    notes             varchar(500)  NULL,
    created_by        uuid          NULL,
    created_at        timestamptz   NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_emp_adv_settle_employee ON employee_advance_settlements (employee_id, settle_date);
CREATE INDEX IF NOT EXISTS ix_emp_adv_settle_advance ON employee_advance_settlements (advance_id);
CREATE INDEX IF NOT EXISTS ix_emp_adv_settle_line ON employee_advance_settlements (source_line_id);

CREATE TABLE IF NOT EXISTS employee_advance_installments (
    id          uuid          PRIMARY KEY,
    advance_id  uuid          NOT NULL REFERENCES employee_advances(id) ON DELETE CASCADE,
    no          integer       NOT NULL CHECK (no > 0),
    due_date    date          NOT NULL,
    amount      numeric(18,4) NOT NULL CHECK (amount > 0),
    paid_amount numeric(18,4) NOT NULL DEFAULT 0,
    status      varchar(12)   NOT NULL DEFAULT 'open' CHECK (status IN ('open','partial','paid')),
    created_at  timestamptz   NOT NULL DEFAULT now(),
    UNIQUE (advance_id, no)
);

CREATE INDEX IF NOT EXISTS ix_emp_adv_installment_due ON employee_advance_installments (due_date, status);
CREATE INDEX IF NOT EXISTS ix_emp_adv_installment_advance ON employee_advance_installments (advance_id);

-- 3) فهرسة سريعة لالتقاط التسجيلات الجديدة على حسابات الموظفين — 0226
CREATE INDEX IF NOT EXISTS ix_employees_treatment_account ON employees (treatment_account_id)
    WHERE treatment_account_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_jel_account_entry_date ON journal_entry_lines (account_id, entry_date);

-- 4) نوع مصدر مستقل لقيود تسوية السلف (كي لا يتعارض مع قيد السلفة الأصلي
--    في الفهرس الفريد ux_journal_entries_source (source_type, source_id)) — 0226
ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement'));

