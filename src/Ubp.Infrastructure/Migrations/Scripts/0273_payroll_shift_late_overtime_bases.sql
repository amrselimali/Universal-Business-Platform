-- 0273 — فصل أساس حساب «التأخير/الغياب» عن أساس حساب «الإضافي» في الوردية
-- ---------------------------------------------------------------------------
-- (أ) عمود 0272 `calculation_basis` كان يخدم الاثنين معاً؛ صار معناه «أساس التأخير»
--     ويُعاد تسميته `late_basis` (ويُنشأ لو لم يكن 0272 قد طُبِّق أصلاً).
-- (ب) عمود جديد `overtime_basis`:
--       shift        = الإضافي بعد عدد ساعات الوردية (المجدول من توقيت الوردية − الراحة) — الافتراضي.
--       appointments = الإضافي بعد نهاية مواعيد الموظف المسجلة في شاشة مواعيد الموظفين.
--     أساس التأخير لا يؤثر على الإضافي والعكس صحيح.
-- (ج) القيمتان الافتراضيتان 'shift' للاثنين: لا تغيير حسابي لأي وردية قائمة.
-- (د) بلا أي DELETE أو تحديث جماعي للصفوف القائمة.
-- ---------------------------------------------------------------------------

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.columns
               WHERE table_schema = current_schema()
                 AND table_name = 'attendance_shifts'
                 AND column_name = 'calculation_basis') THEN
        ALTER TABLE attendance_shifts RENAME COLUMN calculation_basis TO late_basis;
    END IF;
END $$;

ALTER TABLE attendance_shifts
    ADD COLUMN IF NOT EXISTS late_basis varchar(20) NOT NULL DEFAULT 'shift',
    ADD COLUMN IF NOT EXISTS overtime_basis varchar(20) NOT NULL DEFAULT 'shift';

ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_calculation_basis;
ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_late_basis;
ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_overtime_basis;

ALTER TABLE attendance_shifts
    ADD CONSTRAINT ck_attendance_shift_late_basis
        CHECK (late_basis IN ('shift', 'appointments')),
    ADD CONSTRAINT ck_attendance_shift_overtime_basis
        CHECK (overtime_basis IN ('shift', 'appointments'));

COMMENT ON COLUMN attendance_shifts.late_basis IS
    'أساس حساب التأخير/الغياب: shift = توقيت الوردية، appointments = مواعيد الموظفين (0273).';
COMMENT ON COLUMN attendance_shifts.overtime_basis IS
    'أساس حساب الإضافي: shift = بعد عدد ساعات الوردية، appointments = بعد مواعيد الموظفين (0273).';
