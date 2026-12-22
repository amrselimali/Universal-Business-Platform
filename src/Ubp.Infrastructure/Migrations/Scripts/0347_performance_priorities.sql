-- 0347 — أولويات الأداء الباقية (فهارس فقط، بلا تغيير أي معادلة أو عرض):
-- قائمة الشفتات، بحث العميل بالحقول المخصصة، فحص النقدية وحارس
-- الخزينة، وترقيم المصروفات والإيصالات من الخادم.

-- إجمالي تحصيلات كل شفت في القائمة يقرأ سندات الفرع داخل نافذة الشفت.
CREATE INDEX IF NOT EXISTS ix_vouchers_branch_type_created
    ON vouchers (branch_id, voucher_type, created_at);
-- بحث الحقول المخصصة (الكود الورقي وغيره) بشرط مسبق مفهرس.
CREATE INDEX IF NOT EXISTS ix_customers_custom_fields_trgm
    ON customers USING gin ((custom_fields::text) gin_trgm_ops);
CREATE INDEX IF NOT EXISTS ix_suppliers_custom_fields_trgm
    ON suppliers USING gin ((custom_fields::text) gin_trgm_ops);
CREATE INDEX IF NOT EXISTS ix_customers_code ON customers (code);
CREATE INDEX IF NOT EXISTS ix_suppliers_code ON suppliers (code);
-- قيود حارس الخزينة وفحص النقدية بحساب الخزينة وفرعها وتاريخها.
CREATE INDEX IF NOT EXISTS ix_journal_lines_account_branch_date
    ON journal_entry_lines (account_id, branch_id, entry_date);
CREATE INDEX IF NOT EXISTS ix_journal_entries_branch_status_date
    ON journal_entries (branch_id, status, entry_date);
-- أحدث مصروفات/مرتجعات كل فرع لصفحة الجدول الموحّد.
CREATE INDEX IF NOT EXISTS ix_operating_expenses_branch_date_created
    ON operating_expenses (branch_id, doc_date DESC, created_at DESC);
CREATE INDEX IF NOT EXISTS ix_purchase_returns_branch_date_created
    ON purchase_returns (branch_id, doc_date DESC, created_at DESC);
CREATE INDEX IF NOT EXISTS ix_operating_expense_payments_expense_status
    ON operating_expense_payments (expense_id, status);
CREATE INDEX IF NOT EXISTS ix_purchase_return_lines_return
    ON purchase_return_lines (return_id, line_no);
