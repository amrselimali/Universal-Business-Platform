-- 0356 — إعداد فرع: اشتراط دوام اليوم التالي في الشفت المسائي فقط
-- يعمل عند إطفاء الخيار العام (0329): الشرط فقط عند محاولة الإقفال
-- اليدوي بعد 18:00 بتوقيت القاهرة. الافتراضي FALSE حتى لا يتغير
-- سلوك أي فرع قائم، والإقفال الآلي لا يمر بهذا الشرط أصلاً.
ALTER TABLE branches
    ADD COLUMN IF NOT EXISTS require_next_day_schedule_in_evening_shift_only
        boolean NOT NULL DEFAULT FALSE;

COMMENT ON COLUMN branches.require_next_day_schedule_in_evening_shift_only IS
    'اشتراط دوام/موعد اليوم التالي لموظفي إدارة الوقت في الشفت المسائي فقط (بعد 18:00 القاهرة) عند إطفاء الخيار العام — 0356';
