-- 0340 — سداد المصروفات التشغيلية الآجلة على المورد: سجل سداد مرتبط
-- بالمستند نفسه وسند الصرف وقيده، جزئياً أو كلياً، دون تغيير قيمة
-- المصروف أو قيده الأصلي. السداد المرحّل لا يُحذف.

CREATE TABLE IF NOT EXISTS operating_expense_payments (
    id uuid PRIMARY KEY,
    expense_id uuid NOT NULL REFERENCES operating_expenses(id) ON DELETE RESTRICT,
    branch_id uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    supplier_id uuid NOT NULL REFERENCES suppliers(id) ON DELETE RESTRICT,
    treasury_id uuid NOT NULL REFERENCES treasuries(id) ON DELETE RESTRICT,
    treasury_method_id uuid REFERENCES treasury_methods(id) ON DELETE RESTRICT,
    voucher_id uuid NOT NULL UNIQUE REFERENCES vouchers(id) ON DELETE RESTRICT,
    journal_entry_id uuid REFERENCES journal_entries(id) ON DELETE RESTRICT,
    shift_id uuid REFERENCES cashier_shifts(id) ON DELETE RESTRICT,
    amount numeric(18,2) NOT NULL CHECK (amount > 0),
    doc_date date NOT NULL,
    notes text,
    status varchar(20) NOT NULL DEFAULT 'posted',
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_operating_expense_payments_expense
    ON operating_expense_payments (expense_id, created_at);
CREATE INDEX IF NOT EXISTS ix_operating_expense_payments_branch_date
    ON operating_expense_payments (branch_id, doc_date DESC);
