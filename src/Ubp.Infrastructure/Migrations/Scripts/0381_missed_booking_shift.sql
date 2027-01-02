-- إضافة عملية فائتة داخل شفت مغلق مراجعته معلقة (0381): حجز الخدمة
-- الفائت يُربط بالشفت المستهدف صراحةً بدل نافذة وقت الإنشاء، فيظهر
-- تحصيله في تقريره ويرحّل مع اعتماد مراجعته. التنفيذ له shift_id أصلاً.
-- القديم فارغ كما هو.
ALTER TABLE bookings
    ADD COLUMN IF NOT EXISTS shift_id uuid REFERENCES cashier_shifts(id);
CREATE INDEX IF NOT EXISTS ix_bookings_shift
    ON bookings (shift_id) WHERE shift_id IS NOT NULL;
