-- 0314 — معرّف طريقة سداد الموظف: لا كود وحده بعد اليوم
-- ---------------------------------------------------------------------------
-- المشكلة: كل خزينة لها طريقة افتراضية بكود 'DEFAULT' (تُزامنها SyncDefaultMethodAsync)،
-- والفهرس الفريد على treasury_methods هو (treasury_id, code) فقط، فثماني خزائن تعني
-- ثمانية صفوف بنفس الكود. وكانت إعدادات السداد وخطة السداد تخزّنان **الكود** وحده،
-- فالقائمة تعرض طريقة واحدة وتُخفي الباقي، والصرف يحل الطريقة بالكود مع LIMIT 1 فيصرف
-- من أول خزينة لا من التي اختارها المستخدم.
--
-- الحل: معرّف الطريقة يُخزَّن مع السطر (ويبقى الكود للتوافق والعرض والتقارير).
-- لا backfill: الصفوف القديمة بكود 'DEFAULT' غير محدَّدة أصلاً (لا خزينة محفوظة)،
-- فتُعلَّم في الشاشة «غير محددة» ويُطلب اختيارها مرة واحدة — بلا تخمين.
-- لا مساس بأي صف قائم ولا بأي منطق خزائن آخر (السندات/المصروفات/الشفت تقرأ 'DEFAULT'
-- داخل خزينة واحدة، فسلوكها لا يتغير).

ALTER TABLE employee_payment_settings
    ADD COLUMN IF NOT EXISTS treasury_method_id uuid REFERENCES treasury_methods(id) ON DELETE RESTRICT;

ALTER TABLE payroll_payment_plan_lines
    ADD COLUMN IF NOT EXISTS treasury_method_id uuid REFERENCES treasury_methods(id) ON DELETE RESTRICT;

CREATE INDEX IF NOT EXISTS ix_employee_payment_settings_method
    ON employee_payment_settings (treasury_method_id)
    WHERE treasury_method_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_payroll_payment_plan_method
    ON payroll_payment_plan_lines (treasury_method_id)
    WHERE treasury_method_id IS NOT NULL;

COMMENT ON COLUMN employee_payment_settings.treasury_method_id IS
    'طريقة الخزينة المختارة (0314) — الكود وحده لا يميّز طرق الخزائن الافتراضية المكررة.';
COMMENT ON COLUMN payroll_payment_plan_lines.treasury_method_id IS
    'طريقة الخزينة المختارة لسطر الخطة (0314) — الكود يبقى للعرض والتوافق.';
