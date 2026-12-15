-- 0294 — تقريب صرف فعلي لصافي المرتب: عند التفعيل يُقرَّب صافي كل
-- موظف في الدورة لأقرب قيمة تقريب مضبوطة من شاشة فحوصات ومخرجات
-- المرتبات (افتراضياً مفعّل بقيمة 5 بطلب صاحب المشروع)، ويكون الصافي
-- المقرب هو مبلغ الصرف والقيود، مع سطر تفصيل «فرق تقريب الصافي»
-- يوازن الإجمالي والخصومات والصافي. الدورات المحسوبة قبل هذا
-- الترحيل تبقى كما هي حتى تُعاد حساباتها.

ALTER TABLE payroll_output_settings
    ADD COLUMN IF NOT EXISTS net_rounding_enabled boolean NOT NULL DEFAULT true;
ALTER TABLE payroll_output_settings
    ADD COLUMN IF NOT EXISTS net_rounding_step numeric(18,2) NOT NULL DEFAULT 5;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_payroll_output_settings_net_rounding_step'
    ) THEN
        ALTER TABLE payroll_output_settings
            ADD CONSTRAINT ck_payroll_output_settings_net_rounding_step
            CHECK (net_rounding_step > 0);
    END IF;
END $$;

COMMENT ON COLUMN payroll_output_settings.net_rounding_enabled IS
    'تفعيل تقريب صرف صافي المرتب لأقرب قيمة تقريب (0294) — يُضبط من شاشة فحوصات ومخرجات المرتبات.';
COMMENT ON COLUMN payroll_output_settings.net_rounding_step IS
    'قيمة تقريب صرف صافي المرتب (0294): يُقرَّب الصافي لأقرب مضاعف لها عند حساب الدورة.';
