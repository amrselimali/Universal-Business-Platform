-- 0376: رقم الحساب/المحفظة على سطر خطة صرف الدورة، منسوخًا من إعدادات سداد
-- ملف الموظف وقت التعبئة وقابلًا لتعديله استثناءً في سطر هذه الدورة فقط
-- دون تغيير إعدادات ملف الموظف. السطور القائمة تبقى فارغة.
ALTER TABLE payroll_payment_plan_lines
    ADD COLUMN IF NOT EXISTS account_reference text;
COMMENT ON COLUMN payroll_payment_plan_lines.account_reference IS
    'رقم الحساب/المحفظة لسطر خطة الصرف من ملف الموظف، استثناء الدورة لا يغيّر الملف';
