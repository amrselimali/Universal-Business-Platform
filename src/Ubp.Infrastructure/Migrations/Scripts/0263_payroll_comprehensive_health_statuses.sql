-- 0263 — حالات التأمين الصحي الشامل + إصلاح قيد كود قواعد التأمين الصحي
-- ---------------------------------------------------------------------------
-- لا توجد أي بيانات بذرة هنا: الجدول يبدأ فارغاً، وكل شيء يدخله المستخدم من الشاشة.
-- الحالة تحدد خضوع الموظف للتأمين الصحي الشامل وتشير (اختيارياً) إلى كود قاعدة
-- تأمين صحي شامل بعينها — فتُحسب حصصه بنسب تلك القاعدة بدل قاعدة التاريخ الواحدة.
-- بلا حالة شاملة يُحسب الموظف كما قبل تماماً (قاعدة التاريخ + الحالة التأمينية العامة).
-- (لا DELETE ولا UPDATE لصف قائم — إضافات مخطط فقط.)
--
-- إصلاح خلل قديم: جدول payroll_health_insurance_rules أُنشئ في 0119 بلا UNIQUE(code)
-- و0127 أعادت CREATE TABLE IF NOT EXISTS فلم تضف القيد أبداً، فيفشل
-- ON CONFLICT (code) في CreateHealthInsuranceRuleAsync بخطأ 42P10 على مخطط جديد.
-- الفهرس الفريد يُنشأ هنا فقط إن لم توجد أكواد مكررة؛ وإن وُجدت يُسجَّل تنبيه
-- ويبقى الإصلاح يدوياً (تنظيف الأكواد المكررة ثم إعادة تشغيل الترحيل).

CREATE TABLE IF NOT EXISTS payroll_comprehensive_health_statuses (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    code varchar(50) NOT NULL UNIQUE,
    name_ar varchar(200) NOT NULL,
    name_en varchar(200),
    is_subject boolean NOT NULL,
    health_rule_code varchar(50),
    is_active boolean NOT NULL DEFAULT true,
    notes text,
    version integer NOT NULL DEFAULT 1,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_payroll_comprehensive_health_statuses_active
    ON payroll_comprehensive_health_statuses (is_active);

-- حقل الحالة الشاملة على ملف موظف المرتبات (NULL للصفوف القائمة = بلا حالة شاملة).
ALTER TABLE payroll_employee_profiles
    ADD COLUMN IF NOT EXISTS comprehensive_health_status_code varchar(50);

DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM payroll_health_insurance_rules
        GROUP BY code HAVING count(*) > 1
    ) THEN
        RAISE NOTICE 'payroll_health_insurance_rules has duplicate codes — unique index skipped, clean up duplicates first';
    ELSE
        CREATE UNIQUE INDEX IF NOT EXISTS ux_payroll_health_insurance_rules_code
            ON payroll_health_insurance_rules (code);
    END IF;
END $$;
