-- 0313 — الصافي السالب: تحويله لسلفة على الموظف مصدرها الدورة
-- ---------------------------------------------------------------------------
-- القرار: الصافي السالب لا يوقف حساب الدورة ولا صرفها؛ الفرق السالب يُسجَّل
-- سلفة على الموظف مصدرها الدورة، وتُخصم في الدورة القادمة عبر LOAN_DEDUCTION
-- مثل أي سلفة قائمة. هذا الملف يفتح للمخطط مكان المصدر والمرجع فقط؛
-- ولا يمسّ أي صف قائم ولا أي مبلغ.
--
-- (1) source_kind / source_run_id: نوع المصدر ومرجعه. السلف اليدوية تبقى NULL
--     (سلوكها كما هو)، وسلف الصافي السالب تحمل 'payroll_negative_net' + معرّف
--     الدورة الذي أنشأها.
-- (2) فهرس فريد (دورة، موظف) على صفوف المصدر فقط: إعادة حساب الدورة تُحدِّث
--     الصف نفسه ولا تُكرّره — بند «ما يتكررش التسجيل».
-- (3) charge_account_id: يُحسم وقت **الترحيل** (قيد مدين حساب سلف الموظفين /
--     دائن المستحقات) لا وقت الحساب، فحساب المرتبات لا يحمل إعدادات الترحيل.
--     القيد الجديد يُلزم الحساب لكل صف إلا صفوف الصافي السالب قبل ترحيلها،
--     فلا يُفتح الباب لأي سلفة أخرى بلا حساب تحميل.

ALTER TABLE employee_advances
    ADD COLUMN IF NOT EXISTS source_kind varchar(40);

ALTER TABLE employee_advances
    ADD COLUMN IF NOT EXISTS source_run_id uuid REFERENCES payroll_runs(id) ON DELETE SET NULL;

CREATE UNIQUE INDEX IF NOT EXISTS ux_employee_advances_source_run_employee
    ON employee_advances (source_run_id, employee_id)
    WHERE source_run_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_employee_advances_source_run
    ON employee_advances (source_run_id)
    WHERE source_run_id IS NOT NULL;

ALTER TABLE employee_advances ALTER COLUMN charge_account_id DROP NOT NULL;

ALTER TABLE employee_advances DROP CONSTRAINT IF EXISTS ck_employee_advances_charge_account;
ALTER TABLE employee_advances ADD CONSTRAINT ck_employee_advances_charge_account
    CHECK (charge_account_id IS NOT NULL OR source_kind = 'payroll_negative_net');

COMMENT ON COLUMN employee_advances.source_kind IS
    'مصدر صف السلفة: NULL = سلفة يدوية، payroll_negative_net = صافي سالب في دورة — 0313.';
COMMENT ON COLUMN employee_advances.source_run_id IS
    'الدورة التي أنشأت السلفة (صافي سالب) — فريد مع الموظف فلا تتكرر بإعادة الحساب — 0313.';
