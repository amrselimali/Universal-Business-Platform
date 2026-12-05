-- 0261 — المعاملات الضريبية للموظفين + أعمدة المادة 8 + ربط الرصيد بالسياسة
-- ---------------------------------------------------------------------------
-- لا توجد أي بيانات بذرة هنا: الجداول تبدأ فارغة، وكل شيء يدخله المستخدم من الشاشات.
-- (لا DELETE ولا UPDATE لصف قائم — إضافات مخطط فقط.)
--
-- 1) payroll_tax_treatments: تعريف معاملة ضريبية (تصنيف الموظف) تربط الموظف بسياسة
--    ضريبية أو بطريقة حساب (شرائح / نسبة موحدة / معفى / 10% تحت الحساب).
-- 2) payroll_tax_brackets.income_band_upper_limit: عمود المادة 8 متعدد الأعمدة —
--    الحد الأعلى لإجمالي الوعاء الذي تنتمي إليه الشريحة (NULL = ينطبق على كل الأعمدة،
--    وهو سلوك الصفوف القائمة دون تغيير).
-- 3) payroll_tax_balances.policy_id / treatment_id: الرصيد التراكمي يُربط بالسياسة
--    (والمعاملة) حتى لا يُرحَّل رصيد سياسة قديمة عند تغيير سياسة الموظف.
--    الصفوف القائمة تبقى NULL فيهما = مفتاح قديم كما هو (بلا إعادة ضبط للأرصدة).
-- 4) payroll_tax_exemptions.is_personal_exemption: تمييز صفوف الإعفاء الشخصي حتى
--    يمنعها المحرك عن معاملة «لا يستحق الإعفاء الشخصي» دون المساس بباقي الإعفاءات.
--    القيمة الافتراضية false — الإعفاءات القائمة لا تتغير حتى يميّزها المستخدم
--    من شاشة إعدادات الضريبة.

CREATE TABLE IF NOT EXISTS payroll_tax_treatments (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    code varchar(50) NOT NULL UNIQUE,
    name_ar varchar(200) NOT NULL,
    name_en varchar(200),
    calculation_method varchar(30) NOT NULL
        CHECK (calculation_method IN ('BRACKETS', 'FLAT', 'EXEMPT', 'FLAT_10_ON_ACCOUNT')),
    tax_policy_code varchar(50),
    flat_rate numeric(9,6) CHECK (flat_rate > 0 AND flat_rate <= 1),
    personal_exemption_eligible boolean NOT NULL DEFAULT true,
    is_active boolean NOT NULL DEFAULT true,
    notes text,
    version integer NOT NULL DEFAULT 1,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    CHECK (calculation_method <> 'BRACKETS' OR tax_policy_code IS NOT NULL),
    CHECK (calculation_method <> 'FLAT' OR flat_rate IS NOT NULL)
);

CREATE INDEX IF NOT EXISTS ix_payroll_tax_treatments_active
    ON payroll_tax_treatments (is_active);

ALTER TABLE payroll_tax_brackets
    ADD COLUMN IF NOT EXISTS income_band_upper_limit numeric(19,4)
        CHECK (income_band_upper_limit IS NULL OR income_band_upper_limit > 0);

ALTER TABLE payroll_tax_balances
    ADD COLUMN IF NOT EXISTS policy_id uuid
        REFERENCES payroll_tax_policies(id) ON DELETE RESTRICT,
    ADD COLUMN IF NOT EXISTS treatment_id uuid
        REFERENCES payroll_tax_treatments(id) ON DELETE RESTRICT;

CREATE INDEX IF NOT EXISTS ix_payroll_tax_balances_policy
    ON payroll_tax_balances (employee_id, policy_id, treatment_id);

ALTER TABLE payroll_tax_exemptions
    ADD COLUMN IF NOT EXISTS is_personal_exemption boolean NOT NULL DEFAULT false;

-- 5) payroll_employee_profiles.tax_treatment_effective_from: تاريخ سريان معاملة
--    الموظف الحالية — يُسجَّل عند تغيير المعاملة. NULL للصفوف القائمة (بلا إعادة
--    كتابة صامتة): المعاملة المخزنة تسري من أول دورة بعد تعيينها، والرصيد التراكمي
--    يُربط بالمعاملة/السياسة (البند 3) فيبدأ من صفر تحت المعاملة الجديدة تلقائياً.
ALTER TABLE payroll_employee_profiles
    ADD COLUMN IF NOT EXISTS tax_treatment_effective_from date;
