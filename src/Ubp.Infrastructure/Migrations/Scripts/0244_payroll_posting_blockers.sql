-- 0244 — إصلاحات حاجبة سابقة اكتُشفت أثناء التحقق من الإصلاح 1 (خارج الإصلاح 1)
-- ---------------------------------------------------------------------------
-- كل بند بحارس IF EXISTS / IF NOT EXISTS فيعمل على قاعدة جديدة أو مُرقَّعة.
-- لا يُسقط الفهرس ux_journal_entries_source — إصلاحه في C# (PayrollPostingService).
-- (1) عمود is_approved الناقص في payroll_health_insurance_rules: أنشأه 0119 بدونه،
--     و0127 بصيغة CREATE TABLE IF NOT EXISTS لم تضفه (الجدول كان موجوداً)؛
--     وGetHealthInsuranceRuleAsync يقرأه في كل حساب فيفشل بدونه.
-- (2) ck_payroll_run_status: القائمة القديمة من 0178 (6 حالات) ترفض الحالات الجديدة
--     من PayrollRunStatuses — تُستبدل بكل الحالات الـ 11 من الكلاس.
-- (3) ck_payroll_transaction_type: القائمة القديمة من 0178 (4 أنواع) ترفض الأنواع
--     التي يكتبها الكود فعلاً (TAXABLE / DUE / WITHHELD — PayrollStatutoryRepository).
-- (4) ck_journal_entries_source_type: القائمة الحالية من 0237 + 'payroll' (مصدر قيود
--     ترحيل الدورة — EntrySources.Payroll) وإلا فشل ترحيل أي دورة.
-- (5) payroll_journal_links.posting_type varchar(30) → varchar(64): الكود يُدرج
--     "accrual:<guid>" بطول 40 (PayrollRunRepository.SaveJournalLinkAsync).

-- (1) عمود is_approved في قواعد التأمين الصحي — 0244
ALTER TABLE payroll_health_insurance_rules
    ADD COLUMN IF NOT EXISTS is_approved boolean NOT NULL DEFAULT false;

-- (2) حالات الدورة: كل الحالات من PayrollRunStatuses — 0244
ALTER TABLE payroll_runs DROP CONSTRAINT IF EXISTS ck_payroll_run_status;
ALTER TABLE payroll_runs ADD CONSTRAINT ck_payroll_run_status
    CHECK (status IN ('draft', 'calculating', 'calculated', 'needs_correction',
                      'under_review', 'approved', 'posted', 'partially_paid',
                      'paid', 'closed', 'cancelled'));

-- (3) أنواع حركات الضريبة: + TAXABLE وDUE وWITHHELD — 0244
ALTER TABLE payroll_tax_transactions DROP CONSTRAINT IF EXISTS ck_payroll_transaction_type;
ALTER TABLE payroll_tax_transactions ADD CONSTRAINT ck_payroll_transaction_type
    CHECK (transaction_type IN ('WITHHOLD', 'CREDIT', 'REFUND', 'ADJUSTMENT',
                                'TAXABLE', 'DUE', 'WITHHELD'));

-- (4) نوع مصدر القيد: قائمة 0237 الحالية + 'payroll' — 0244
ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment',
                           'employee_penalty', 'treasury_shortage',
                           'booking_price_adjustment', 'payroll'));

-- (5) نوع ترحيل رابط القيد: يتسع لـ "accrual:<guid>" (40 حرفاً) — 0244
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.columns
               WHERE table_schema = 'public'
                 AND table_name = 'payroll_journal_links'
                 AND column_name = 'posting_type') THEN
        ALTER TABLE payroll_journal_links
            ALTER COLUMN posting_type TYPE varchar(64);
    END IF;
END
$$;
