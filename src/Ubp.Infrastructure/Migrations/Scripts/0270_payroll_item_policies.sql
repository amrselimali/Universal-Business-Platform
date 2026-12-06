-- 0270 — بنود مرتب يدوية للموظف + سياسات حساب البنود
-- ---------------------------------------------------------------------------
-- (أ) payroll_employee_items: تفعيل بنود المرتب لكل موظف + قيمة الخلية اليدوية
-- (المبلغ الشهري للبند). صف لكل (موظف، بند) غير نظامي؛ البنود النظامية
-- (OVERTIME وABSENCE_DEDUCTION وLOAN_DEDUCTION وPENALTY_DEDUCTION) تُحسب
-- تلقائياً ولا تُخزَّن هنا. صف مفقود = بند غير مفعّل (بلا حذف لأي بيانات).
-- (ب) payroll_item_policies: سياسة حساب واحدة لكل بند في نافذة سريان
-- (نفس نمط فترات النطاق الضريبي: نفس effective_from = تحديث موضعي،
-- وeffective_from جديد = فترة جديدة؛ وسياسة لاحقة تغلق السابقة تلقائياً في
-- اليوم السابق — إحلال للأمام — بينما سياسة تبدأ قبل فترة قائمة وتغطي
-- بدايتها مرفوضة كتداخل على مستوى التطبيق).
-- الطرق: fixed (قيمة الخلية) / percentage (% من أساس) / formula (كود معادلة)
-- / overtime / absence (بارامترات قاعدة الحضور لكل بند على حدة).
-- (ج) بذر سياستي الإضافي وخصم الغياب من الصف الواحد الحالي لقاعدة الحضور
-- (payroll_attendance_settings) بسريان من 2000-01-01 حتى لا يتغير سلوك
-- أي دورة قائمة؛ شاشة إعدادات الحضور تبقى الافتراضي عند غياب سياسة.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS payroll_employee_items (
    id                   uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    employee_id          uuid NOT NULL REFERENCES employees(id) ON DELETE CASCADE,
    payroll_item_id      uuid NOT NULL REFERENCES payroll_items(id) ON DELETE CASCADE,
    is_active            boolean NOT NULL DEFAULT false,
    amount               numeric(18,2) NOT NULL DEFAULT 0,
    created_by           uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at           timestamptz NOT NULL DEFAULT now(),
    updated_by           uuid REFERENCES users(id) ON DELETE SET NULL,
    updated_at           timestamptz NOT NULL DEFAULT now(),
    version              integer NOT NULL DEFAULT 1,
    CONSTRAINT ux_payroll_employee_items UNIQUE (employee_id, payroll_item_id)
);

CREATE INDEX IF NOT EXISTS ix_payroll_employee_items_employee
    ON payroll_employee_items (employee_id);

CREATE TABLE IF NOT EXISTS payroll_item_policies (
    id                   uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    payroll_item_id      uuid NOT NULL REFERENCES payroll_items(id) ON DELETE CASCADE,
    method               varchar(20) NOT NULL,
    parameters           jsonb NOT NULL DEFAULT '{}'::jsonb,
    formula_code         varchar(100),
    effective_from       date NOT NULL,
    effective_to         date,
    is_active            boolean NOT NULL DEFAULT true,
    created_by           uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at           timestamptz NOT NULL DEFAULT now(),
    updated_by           uuid REFERENCES users(id) ON DELETE SET NULL,
    updated_at           timestamptz NOT NULL DEFAULT now(),
    version              integer NOT NULL DEFAULT 1,
    CONSTRAINT ux_payroll_item_policies_from UNIQUE (payroll_item_id, effective_from),
    CHECK (method IN ('fixed', 'percentage', 'formula', 'overtime', 'absence')),
    CHECK (effective_to IS NULL OR effective_to >= effective_from)
);

CREATE INDEX IF NOT EXISTS ix_payroll_item_policies_item
    ON payroll_item_policies (payroll_item_id, effective_from DESC);

-- بذر سياستي الإضافي وخصم الغياب من قاعدة الحضور العامة الحالية.
DO $$
DECLARE
    v_item_id uuid;
    v_settings payroll_attendance_settings%ROWTYPE;
BEGIN
    SELECT * INTO v_settings
      FROM payroll_attendance_settings ORDER BY updated_at, id LIMIT 1;
    IF v_settings.id IS NULL THEN
        RETURN;
    END IF;

    SELECT id INTO v_item_id FROM payroll_items WHERE code = 'OVERTIME';
    IF v_item_id IS NOT NULL THEN
        INSERT INTO payroll_item_policies
            (payroll_item_id, method, parameters, effective_from)
        VALUES (v_item_id, 'overtime',
                jsonb_build_object(
                    'overtime_multiplier', v_settings.overtime_multiplier,
                    'hours_per_day', v_settings.hours_per_day,
                    'proration_method', v_settings.proration_method,
                    'weekend_days', v_settings.weekend_days),
                DATE '2000-01-01')
        ON CONFLICT (payroll_item_id, effective_from) DO NOTHING;
    END IF;

    SELECT id INTO v_item_id FROM payroll_items WHERE code = 'ABSENCE_DEDUCTION';
    IF v_item_id IS NOT NULL THEN
        INSERT INTO payroll_item_policies
            (payroll_item_id, method, parameters, effective_from)
        VALUES (v_item_id, 'absence',
                jsonb_build_object(
                    'absence_enabled', v_settings.absence_enabled,
                    'absence_basis', v_settings.absence_basis,
                    'hours_per_day', v_settings.hours_per_day,
                    'proration_method', v_settings.proration_method,
                    'weekend_days', v_settings.weekend_days),
                DATE '2000-01-01')
        ON CONFLICT (payroll_item_id, effective_from) DO NOTHING;
    END IF;
END
$$;
