-- 0232 — شاشة السلف: مصدر دفع بحساب من الشجرة + جزاءات الموظفين + تسويات عجز الخزينة
--        + ترحيل السلفة فورًا (بلا تأجيل على الشفت)
ALTER TABLE employee_advances ALTER COLUMN treasury_id DROP NOT NULL;

ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment',
                           'employee_penalty', 'treasury_shortage'));

INSERT INTO posting_default_types
    (key, module, party_type, is_required, sort_order, label_ar, label_en)
VALUES
    ('employee_penalty_revenue', 'expenses', NULL, false, 490,
     'حساب إيرادات جزاءات الموظفين', 'Employee penalties revenue')
ON CONFLICT (key) DO NOTHING;
