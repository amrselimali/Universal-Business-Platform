-- 0276 — إلغاء «قاعدة خصم الغياب والإضافي» ونقل كل قواعدها إلى سياسة الوردية
-- ---------------------------------------------------------------------------
-- (أ) attendance_shifts يأخذ ما كان في الصف الواحد payroll_attendance_settings:
--       absence_enabled            تفعيل خصم الغياب
--       absence_basis              gross | insurable
--       overtime_multiplier        معامل الإضافي (0..10)
--       proration_method           calendar | working_days
--       weekend_days               أيام عطلة نهاية الأسبوع (نص إنجليزي مفصول بفاصلة)
--     وساعات يوم العمل تُشتق من دقائق الوردية المجدولة (نهاية − بداية − راحة) ÷ 60.
-- (ب) نقل قيم الصف الواحد القائم إلى كل الورديات **مرة واحدة قبل الحذف** حتى لا
--     يتغير حساب أي وردية قائمة؛ ثم حذف الجدول نهائياً.
-- (ج) قيود CHECK على الأساس والتنسيب ومعامل الإضافة.
-- ---------------------------------------------------------------------------

ALTER TABLE attendance_shifts
    ADD COLUMN IF NOT EXISTS absence_enabled boolean NOT NULL DEFAULT true,
    ADD COLUMN IF NOT EXISTS absence_basis varchar(20) NOT NULL DEFAULT 'gross',
    ADD COLUMN IF NOT EXISTS overtime_multiplier numeric(5,2) NOT NULL DEFAULT 1,
    ADD COLUMN IF NOT EXISTS proration_method varchar(20) NOT NULL DEFAULT 'calendar',
    ADD COLUMN IF NOT EXISTS weekend_days varchar(120);

DO $$
DECLARE v_settings record;
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.tables
               WHERE table_schema = current_schema()
                 AND table_name = 'payroll_attendance_settings') THEN
        SELECT * INTO v_settings FROM payroll_attendance_settings
         ORDER BY updated_at, id LIMIT 1;
        IF v_settings.id IS NOT NULL THEN
            UPDATE attendance_shifts SET
                absence_enabled = COALESCE(v_settings.absence_enabled, absence_enabled),
                absence_basis = COALESCE(v_settings.absence_basis, absence_basis),
                overtime_multiplier = COALESCE(v_settings.overtime_multiplier, overtime_multiplier),
                proration_method = COALESCE(v_settings.proration_method, proration_method),
                weekend_days = COALESCE(v_settings.weekend_days, weekend_days);
        END IF;
    END IF;
END $$;

ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_absence_basis;
ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_proration_method;
ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_overtime_multiplier;

ALTER TABLE attendance_shifts
    ADD CONSTRAINT ck_attendance_shift_absence_basis
        CHECK (absence_basis IN ('gross', 'insurable')),
    ADD CONSTRAINT ck_attendance_shift_proration_method
        CHECK (proration_method IN ('calendar', 'working_days')),
    ADD CONSTRAINT ck_attendance_shift_overtime_multiplier
        CHECK (overtime_multiplier >= 0 AND overtime_multiplier <= 10);

COMMENT ON COLUMN attendance_shifts.absence_enabled IS
    'تفعيل خصم الغياب لهذه السياسة (0276 — انتقل من القاعدة الواحدة).';
COMMENT ON COLUMN attendance_shifts.absence_basis IS
    'أساس خصم الغياب: gross (الإجمالي) أو insurable (التأميني) — 0276.';
COMMENT ON COLUMN attendance_shifts.overtime_multiplier IS
    'معامل أجر ساعة الإضافي لهذه السياسة — 0276.';
COMMENT ON COLUMN attendance_shifts.proration_method IS
    'طريقة تنسيب الشهر الجزئي: calendar أو working_days — 0276.';
COMMENT ON COLUMN attendance_shifts.weekend_days IS
    'أيام عطلة نهاية الأسبوع لهذه السياسة (\"Friday,Saturday\") — 0276.';

-- إلغاء القاعدة الواحدة بعد نقل قيمها إلى الورديات.
DROP TABLE IF EXISTS payroll_attendance_settings;
