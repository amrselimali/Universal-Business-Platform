-- إضافة عملية فائتة داخل شفت مغلق مراجعته معلقة (0380):
-- المصروف التشغيلي الفائت يُربط بالشفت المستهدف صراحةً بدل نافذة
-- وقت الإنشاء، فيظهر في تقريره ويرحّل مع اعتماد مراجعته.
-- السند وسداد المؤجل لهما shift_id أصلاً. القديم فارغ كما هو.
ALTER TABLE operating_expenses
    ADD COLUMN IF NOT EXISTS shift_id uuid REFERENCES cashier_shifts(id);
CREATE INDEX IF NOT EXISTS ix_operating_expenses_shift
    ON operating_expenses (shift_id) WHERE shift_id IS NOT NULL;
