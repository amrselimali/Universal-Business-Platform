-- 0370 — خيار إعدادات مخرجات المرتبات: إخفاء الموظف الذي كل أعمدته
-- صفر من كشف الدورة وتصديره (عرض فقط). مطفأ افتراضياً فلا يتغير
-- أي سلوك قبل أن يفعّله المستخدم من الشاشة.
ALTER TABLE payroll_output_settings
    ADD COLUMN IF NOT EXISTS hide_zero_employees boolean NOT NULL DEFAULT false;
