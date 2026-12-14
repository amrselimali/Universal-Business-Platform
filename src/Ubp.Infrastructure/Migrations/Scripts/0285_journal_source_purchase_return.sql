-- 0285 — إصلاح ترحيل مرتجع المشتريات: قيد اليومية يُنشأ بنوع مصدر
-- 'purchase_return' (PurchaseReturnRepository.Post) لكن قائمة الأنواع المسموحة
-- في ck_journal_entries_source_type (آخر تعريف 0283) لا تشمله، فيفشل الترحيل
-- بخطأ 23514. أُعيد تعريف القيد بالقائمة الكاملة مضافاً إليها purchase_return.
-- فُحصت كل قيم source_type المستخدمة عند إدخال journal_entries في الكود
-- (حرفية وباراميترية) وكانت هذه القيمة الوحيدة الناقصة.

ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment',
                           'employee_penalty', 'treasury_shortage',
                           'booking_price_adjustment', 'payroll', 'payroll_payment',
                           'employee_session', 'booking_charge', 'purchase_return'));
