-- 0245 — قيد الصرف + ربط خزينة/بنك عند صرف المرتب (البند 1 من خطة باقي دورة المرتبات)
-- ---------------------------------------------------------------------------
-- كل بند بحارس IF EXISTS / IF NOT EXISTS فيعمل على قاعدة جديدة أو مُرقَّعة.
-- (1) أعمدة جديدة على payroll_payments: الخزينة وقيد الصرف وتاريخ الصرف.
-- (2) paid_at للدفعات القديمة يُملأ من created_at: جدول payroll_payment_transactions
--     (وفيه paid_at) غير مستخدم في أي كود إطلاقاً — لا مرجع له في أي ‎.cs أو ‎.razor،
--     فوُجد تعريفه في الميجريشنات فقط — فلا يُعتمد عليه، وcreated_at هو تاريخ
--     الصرف الوحيد المتاح للدفعات القديمة.
-- (3) ck_journal_entries_source_type: القائمة الحالية من 0244 + 'payroll_payment'
--     (مصدر قيد صرف المرتبات) وإلا رفض قيد الصرف عند فحص المصدر.

-- (1) أعمدة الصرف على payroll_payments — 0245
ALTER TABLE payroll_payments
    ADD COLUMN IF NOT EXISTS treasury_id uuid REFERENCES treasuries(id) ON DELETE RESTRICT;
ALTER TABLE payroll_payments
    ADD COLUMN IF NOT EXISTS journal_entry_id uuid REFERENCES journal_entries(id) ON DELETE SET NULL;
ALTER TABLE payroll_payments
    ADD COLUMN IF NOT EXISTS paid_at timestamptz;

-- (2) ملء تاريخ الصرف للدفعات القديمة من تاريخ إنشائها — 0245
UPDATE payroll_payments SET paid_at = created_at WHERE paid_at IS NULL;

-- فهرس ربط الدفعات بالخزينة لكل دورة — 0245
CREATE INDEX IF NOT EXISTS ix_payroll_payments_run_treasury
    ON payroll_payments (payroll_run_id, treasury_id);

-- (3) نوع مصدر القيد: قائمة 0244 + 'payroll_payment' — 0245
ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment',
                           'employee_penalty', 'treasury_shortage',
                           'booking_price_adjustment', 'payroll', 'payroll_payment'));
