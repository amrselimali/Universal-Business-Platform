-- 0251 — وضع اعتماد السلف في سياسة السلف (البند (أ) — أوبشن فوري/مسودة)
-- ---------------------------------------------------------------------------
-- عمود واحد على جدول الصف الواحد payroll_loan_settings (0249): 'draft'
-- (مسودة بانتظار الاعتماد والصرف — السلوك الحالي) أو 'immediate' (اعتماد
-- وصرف فوري عند الإنشاء من شاشتي السلف والمصروفات التشغيلية).
-- بحارس IF NOT EXISTS فيعمل على قاعدة جديدة أو مُرقَّعة؛ والصفوف الموجودة
-- تأخذ الافتراضي 'draft' تلقائياً (NOT NULL DEFAULT) فيبقى السلوك الحالي
-- كما هو بلا أي تغيير صامت.
ALTER TABLE payroll_loan_settings
    ADD COLUMN IF NOT EXISTS approval_mode varchar(20) NOT NULL DEFAULT 'draft';

ALTER TABLE payroll_loan_settings
    DROP CONSTRAINT IF EXISTS ck_payroll_loan_settings_approval_mode;
ALTER TABLE payroll_loan_settings
    ADD CONSTRAINT ck_payroll_loan_settings_approval_mode
    CHECK (approval_mode IN ('draft', 'immediate'));
