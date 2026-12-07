-- 0272 — أساس حساب التأخير والإضافي في الوردية: توقيت الشفت أو مواعيد الموظفين
-- ---------------------------------------------------------------------------
-- (أ) عمود واحد جديد على attendance_shifts: calculation_basis
--     'shift'        = المجدول من توقيت الوردية نفسها (بداية/نهاية − راحة) — الافتراضي.
--     'appointments' = المجدول من نوافذ دوام الموظف المسجلة في شاشة مواعيد الموظفين
--                      (جدول appointments): تُجمع دقائق مواعيد اليوم غير الملغاة وغير
--                      الإجازة؛ السماح وبداية الإضافي يظلان من إعدادات الوردية.
-- (ب) قيمة افتراضية 'shift' لكل الورديات القائمة — لا تغيير سلوك لأي وردية مسجلة،
--     ولا تحديث جماعي (ADD COLUMN ... DEFAULT يملأ القائم تلقائياً).
-- (ج) قيد CHECK يمنع أي قيمة أخرى.
-- ---------------------------------------------------------------------------

ALTER TABLE attendance_shifts
    ADD COLUMN IF NOT EXISTS calculation_basis varchar(20) NOT NULL DEFAULT 'shift';

ALTER TABLE attendance_shifts
    DROP CONSTRAINT IF EXISTS ck_attendance_shift_calculation_basis;

ALTER TABLE attendance_shifts
    ADD CONSTRAINT ck_attendance_shift_calculation_basis
    CHECK (calculation_basis IN ('shift', 'appointments'));

COMMENT ON COLUMN attendance_shifts.calculation_basis IS
    'أساس المجدول لحساب التأخير/الغياب والإضافي: shift = توقيت الوردية، appointments = مواعيد الموظفين (0272).';
