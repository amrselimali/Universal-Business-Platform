-- 0246 — اعتماد التسوية النهائية + ترحيلها وصرفها وربطها بإنهاء الخدمة (البند 5 من خطة باقي دورة المرتبات)
-- ---------------------------------------------------------------------------
-- كل بند بحارس IF EXISTS / IF NOT EXISTS فيعمل على قاعدة جديدة أو مُرقَّعة.
-- (1) أعمدة جديدة على payroll_final_settlements: قيدا الاستحقاق والتصفية، ومنشئ
--     التسوية (لزوم فصل المهام عند الاعتماد)، وتاريخ صرف التسوية وقيد صرفها.
-- (2) payroll_payments.settlement_id: مرجع التسوية لدفعة صرفها؛ وpayroll_run_id
--     يصبح NULLABLE لأن دفعة التسوية بلا دورة (العمود NOT NULL في 0121، وبلا هذا
--     التخفيف يستحيل تسجيل صرف تسوية في الجدول أصلاً — إضافة لازمة لم يذكرها
--     نص الخطة صراحةً، لكن تصميمه (مرجع تسوية على الدفعة) يقتضيها).
-- (3) مفتاحا مصروف بدل الإجازات والمكافأة في posting_default_types (اختياريان،
--     يرجعان إلى payroll_salary_expense إن لم يُضبطا).
-- ملاحظة: لا توسيع لازم لقيم status في payroll_journal_links — لا يوجد أي CHECK
--     على ذلك العمود يمنع قيمة 'reversed' (أكده البند 2 أثناء التنفيذ).

-- (1) أعمدة الترحيل والاعتماد والصرف على payroll_final_settlements — 0246
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS journal_entry_id uuid REFERENCES journal_entries(id) ON DELETE SET NULL;
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS settlement_journal_id uuid REFERENCES journal_entries(id) ON DELETE SET NULL;
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS created_by uuid REFERENCES users(id) ON DELETE SET NULL;
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS paid_at timestamptz;
ALTER TABLE payroll_final_settlements
    ADD COLUMN IF NOT EXISTS payment_journal_entry_id uuid REFERENCES journal_entries(id) ON DELETE SET NULL;

CREATE INDEX IF NOT EXISTS ix_payroll_final_settlements_created_by
    ON payroll_final_settlements (created_by);

-- (2) مرجع التسوية على دفعات الصرف + تخفيف NOT NULL عن payroll_run_id — 0246
ALTER TABLE payroll_payments
    ADD COLUMN IF NOT EXISTS settlement_id uuid REFERENCES payroll_final_settlements(id) ON DELETE RESTRICT;
ALTER TABLE payroll_payments ALTER COLUMN payroll_run_id DROP NOT NULL;

CREATE INDEX IF NOT EXISTS ix_payroll_payments_settlement
    ON payroll_payments (settlement_id);

-- (3) مفتاحا مصروف بدل الإجازات والمكافأة (اختياريان) — 0246
INSERT INTO posting_default_types (key, module, party_type, is_required, sort_order, label_ar, label_en)
VALUES
    ('payroll_leave_expense',    'payroll', NULL, false, 505, 'مصروف بدل رصيد الإجازات', 'Leave balance payment expense'),
    ('payroll_gratuity_expense', 'payroll', NULL, false, 506, 'مصروف مكافأة نهاية الخدمة', 'End of service gratuity expense')
ON CONFLICT (key) DO NOTHING;
