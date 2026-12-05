-- 0254 — جدول تعريف قواعد توزيع الحركات المشتركة (البند (ب): التخزين + التعريف فقط)
-- ---------------------------------------------------------------------------
-- لا يوجد حتى الآن أي كيان "قاعدة توزيع" في الكود: جدول payroll_source_allocations
-- (0116) سجل توزيعات منفذة فقط، والطرق الست مجرد قيد CHECK بلا تعريف مخزَّن.
-- هذا الميجريشن يضيف جدول القواعد نفسه: الكود فريد، الطريقة من الست، والبارامترات
-- jsonb (النسبة للمئوية، المبلغ للثابت، نص المعادلة للمعادلة)، وإصدار يرتفع عند
-- كل تعديل/تعطيل، وتعطيل عبر is_active بدل الحذف (لا DELETE إطلاقاً).
-- بلا بذر قواعد افتراضية. تطبيق القواعد أثناء الدورة (إنشاء اللقطات من الحركات
-- المشتركة) خطوة منفصلة بانتظار قرار مستر — لم تُبنَ هنا، ولا يقرأ محرك الحساب
-- هذا الجدول بعد.

CREATE TABLE IF NOT EXISTS payroll_distribution_rules (
    id         uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    code       varchar(50) NOT NULL,
    name_ar    varchar(200) NOT NULL,
    name_en    varchar(200),
    method     varchar(30) NOT NULL,
    params     jsonb NOT NULL DEFAULT '{}'::jsonb,
    is_active  boolean NOT NULL DEFAULT true,
    version    integer NOT NULL DEFAULT 1,
    created_by uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid REFERENCES users(id) ON DELETE SET NULL,
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_payroll_distribution_rule_method
        CHECK (method IN ('direct', 'percentage', 'fixed', 'equal', 'formula', 'ignore'))
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_payroll_distribution_rules_code
    ON payroll_distribution_rules (code);
CREATE INDEX IF NOT EXISTS ix_payroll_distribution_rules_active
    ON payroll_distribution_rules (is_active, code);

COMMENT ON TABLE payroll_distribution_rules IS
    'قواعد توزيع الحركات المشتركة على الموظفين (تعريف مخزَّن بإصدار): direct / percentage / fixed / equal / formula / ignore — البارامترات jsonb (percent للمئوية 0–100، amount للثابت الموجب، expression للمعادلة). التعطيل عبر is_active=false بدل الحذف. التطبيق أثناء الدورة خطوة منفصلة لم تُبنَ بعد — 0254.';
COMMENT ON COLUMN payroll_distribution_rules.params IS
    'بارامترات الطريقة: percentage → {"percent": n}، fixed → {"amount": n}، formula → {"expression": "..."}، وباقي الطرق {} — 0254.';
COMMENT ON COLUMN payroll_distribution_rules.version IS
    'إصدار القاعدة: يرتفع +1 عند كل تعديل أو تعطيل/تفعيل، وتُسجَّل قيمته في rule_version عند تنفيذ التوزيع — 0254.';
