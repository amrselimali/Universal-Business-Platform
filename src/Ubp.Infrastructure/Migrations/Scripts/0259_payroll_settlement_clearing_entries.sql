-- 0259 — تتبع كامل لقيود تصفية التسوية النهائية (الطفيفة 1)
--
-- الوضع قبلها: PostFinalSettlementClearingAsync يعيد قائمة قيود التصفية كاملة
-- (قيد لكل فرع)، لكن المستدعي كان يأخذ [0] فقط ويحفظه في العمود الأحادي
-- settlement_journal_id — فتسوية بسلف في فرعين يُتتبَّع منها قيد واحد.
-- العمود الأحادي لا يتسع لقائمة، فالتتبع الكامل في جدول ربط جديد؛ والعمود
-- يحتفظ بالأول فقط للتوافق. مسار الإلغاء نفسه كان يعكس الكل أصلاً (يبحث
-- بالمرجع الحتمي PAYROLL-STL-CLR-...) ولم يتغير.
CREATE TABLE IF NOT EXISTS payroll_final_settlement_clearing_entries (
    settlement_id    uuid NOT NULL REFERENCES payroll_final_settlements(id) ON DELETE CASCADE,
    journal_entry_id uuid NOT NULL REFERENCES journal_entries(id) ON DELETE RESTRICT,
    PRIMARY KEY (settlement_id, journal_entry_id)
);

CREATE INDEX IF NOT EXISTS ix_payroll_final_settlement_clearing_entries_entry
    ON payroll_final_settlement_clearing_entries (journal_entry_id);

-- تعبئة رجعية للتسويات المعتمدة قبل هذا الميجريشن من المرجع الحتمي نفسه
-- الذي يعتمد عليه مسار الإلغاء (لا تُخترَع قيود ولا يُحذف شيء).
INSERT INTO payroll_final_settlement_clearing_entries (settlement_id, journal_entry_id)
SELECT s.id, je.id
FROM payroll_final_settlements s
JOIN journal_entries je
  ON je.source_type = 'employee_advance_settlement'
 AND je.reference = 'PAYROLL-STL-CLR-' || replace(s.id::text, '-', '')
ON CONFLICT (settlement_id, journal_entry_id) DO NOTHING;
