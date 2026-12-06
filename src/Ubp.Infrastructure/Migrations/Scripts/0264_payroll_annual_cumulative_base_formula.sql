-- 0264 — الضريبة السنوية التراكمية + معادلة الوعاء الضريبي + تقريب الوعاء + سقوف الإعفاءات
-- ---------------------------------------------------------------------------
-- لا توجد أي بيانات بذرة هنا: كل شيء يدخله المستخدم من الشاشات.
-- (لا DELETE ولا UPDATE لصف قائم — إضافات مخطط فقط.)
--
-- 1) payroll_tax_base_components: معادلة الوعاء الضريبي كما يعرّفها المستخدم من
--    الشاشة لكل سياسة ضريبية — لا تركيبة وعاء ثابتة في الكود بعد اليوم. كل صف
--    مكوّن من مكونات الوعاء بإشارته (+1/-1) وترتيبه؛ والمحرك يمشي عليها
--    بالترتيب ويجمع المكوّنات المشمولة فقط. الأكواد ثابتة وموثقة في الكود
--    (PayrollTaxBaseComponents): GROSS, EMPLOYEE_INSURANCE_SHARE, EXEMPTIONS,
--    PERSONAL_EXEMPTION, INSURANCE_PREMIUMS.
--    إن لم توجد صفوف لسياسة ما يرفض المحرك الحساب بخطأ صريح باسم السياسة
--    (PAYROLL_TAX_BASE_FORMULA_MISSING) — بلا وقوع صامت على تركيبة ثابتة.
-- 2) payroll_tax_policies.round_down_to_10: تقريب صافي الدخل السنوي لأقرب
--    10 جنيهات أقل قبل الشرائح (نعم/لا) — الافتراضي لا.
-- 3) payroll_tax_exemptions.cap_amount / cap_percentage: سقف مبلغ الإعفاء
--    (أو نسبته من الوعاء) — يُؤخذ الأقل منهما عند وجودهما.
--
-- ملاحظة التراكم السنوي: لا تغيير مخطط إضافي مطلوب له — الفترة الضريبية
-- معرّف مشتق في الكود (PayrollStatutoryRepository.TaxPeriodId) صار سنوياً
-- بدل شهري، فتتجمع حركات السنة كلها تحت معرّف السنة نفسه. صفوف الأرصدة
-- الشهرية القديمة تبقى كما هي للتاريخ ولا تُقرأ بعد الترقية؛ والتراكم السنوي
-- يبدأ من أول دورة بعد الترقية.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS payroll_tax_base_components (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    policy_code varchar(50) NOT NULL,
    component_code varchar(50) NOT NULL,
    is_included boolean NOT NULL,
    sign smallint NOT NULL CHECK (sign IN (1, -1)),
    sort_order integer NOT NULL,
    UNIQUE (policy_code, component_code)
);

CREATE INDEX IF NOT EXISTS ix_payroll_tax_base_components_policy
    ON payroll_tax_base_components (policy_code);

ALTER TABLE payroll_tax_policies
    ADD COLUMN IF NOT EXISTS round_down_to_10 boolean NOT NULL DEFAULT false;

ALTER TABLE payroll_tax_exemptions
    ADD COLUMN IF NOT EXISTS cap_amount numeric(18,2) NULL,
    ADD COLUMN IF NOT EXISTS cap_percentage numeric(5,2) NULL;
