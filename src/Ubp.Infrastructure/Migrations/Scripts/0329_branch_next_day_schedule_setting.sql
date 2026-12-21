-- 0329 — إعداد فرع: اشتراط دوام اليوم التالي قبل إقفال الشفت اليدوي
-- كان الشرط مطبقاً على كل الفروع؛ يصبح اختيارياً لكل فرع على حدة.
-- الافتراضي TRUE حتى لا يتغير سلوك أي فرع قائم عند التحديث،
-- والإقفال الآلي لا يمر بهذا الشرط أصلاً.
ALTER TABLE branches
    ADD COLUMN IF NOT EXISTS require_next_day_schedule_before_shift_close
        boolean NOT NULL DEFAULT TRUE;

COMMENT ON COLUMN branches.require_next_day_schedule_before_shift_close IS
    'اشتراط دوام/موعد اليوم التالي لموظفي إدارة الوقت قبل إقفال الشفت اليدوي في هذا الفرع — 0329';
