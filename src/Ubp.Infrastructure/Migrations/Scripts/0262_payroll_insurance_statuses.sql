-- 0262 — الحالات التأمينية للموظفين
-- ---------------------------------------------------------------------------
-- لا توجد أي بيانات بذرة هنا: الجدول يبدأ فارغاً، وكل شيء يدخله المستخدم من الشاشة.
-- الحالة تحدد خضوع الموظف للتأمين الصحي الشامل (مؤمّن/غير مؤمّن) بدل الأكواد
-- الإنجليزية السحرية في الكود؛ تلك الأكواد القديمة (NOT_INSURED/EXEMPT/NONE/NO)
-- تبقى تعمل للصفوف الحالية التي لا تطابق أي صف في هذا الجدول.
-- (لا DELETE ولا UPDATE لصف قائم.)

CREATE TABLE IF NOT EXISTS payroll_insurance_statuses (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    code varchar(50) NOT NULL UNIQUE,
    name_ar varchar(200) NOT NULL,
    name_en varchar(200),
    is_insured boolean NOT NULL,
    is_active boolean NOT NULL DEFAULT true,
    notes text,
    version integer NOT NULL DEFAULT 1,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_payroll_insurance_statuses_active
    ON payroll_insurance_statuses (is_active);
