-- إضافة عملية فائتة داخل شفت مغلق مراجعته معلقة (0382): تسليم النقدية
-- الفائت يُربط بالشفت المستهدف صراحةً بدل نافذة وقت الإنشاء، فيظهر
-- في تقريره وعدّه ويرحّل قيده مع اعتماد مراجعته. القديم فارغ كما هو.
ALTER TABLE cash_handovers
    ADD COLUMN IF NOT EXISTS shift_id uuid REFERENCES cashier_shifts(id);
CREATE INDEX IF NOT EXISTS ix_cash_handovers_shift
    ON cash_handovers (shift_id) WHERE shift_id IS NOT NULL;
