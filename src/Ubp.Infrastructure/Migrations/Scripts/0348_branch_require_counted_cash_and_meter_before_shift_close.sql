-- 0348 — إعداد فرع: اشتراط إدخال النقد المعدود وقراءة الأجهزة قبل إقفال الشفت اليدوي
-- الافتراضي FALSE حتى لا يتغير سلوك أي فرع قائم عند التحديث،
-- والإقفال الآلي لا يمر بهذا الشرط أصلاً.
ALTER TABLE branches
    ADD COLUMN IF NOT EXISTS require_counted_cash_and_meter_reading_before_shift_close
        boolean NOT NULL DEFAULT FALSE;

COMMENT ON COLUMN branches.require_counted_cash_and_meter_reading_before_shift_close IS
    'اشتراط إدخال النقد المعدود للخزائن المتابَعة وقراءة كل جهاز بعدّاد نشط قبل إقفال الشفت اليدوي في هذا الفرع — 0348';
