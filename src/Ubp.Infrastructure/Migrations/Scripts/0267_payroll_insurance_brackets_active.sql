-- 0267 — عمود النشاط لشرائح التأمين المتدرجة
-- ---------------------------------------------------------------------------
-- جدول payroll_insurance_brackets (0126) بلا عمود نشاط: الشرائح كانت تُنشأ
-- بـ SQL خام فقط، ولا سبيل لتعطيل شريحة دون حذفها. العمود الجديد
--   is_active boolean NOT NULL DEFAULT true
-- يتيح التعطيل بدلاً من الحذف (نفس نمط المعاملات/الحالات)، والمحرك يقرأ
-- النشطة فقط (ListInsuranceBracketsAsync). الصفوف القائمة كلها نشطة
-- (DEFAULT true) — لا UPDATE لصف قائم، ولا بذر.
-- ---------------------------------------------------------------------------

ALTER TABLE payroll_insurance_brackets
    ADD COLUMN IF NOT EXISTS is_active boolean NOT NULL DEFAULT true;
