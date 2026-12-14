-- 0288 — المرحلة 3 (التحقق والمخرجات): فحوصات قبل الاعتماد وبوابات قبل
-- الحساب بحدود وشدّة قابلة للضبط من شاشة «فحوصات ومخرجات المرتبات»
-- (/payroll/validation-outputs)، وخطة تقسيم طرق سداد لكل موظف بعمولة
-- تحويل مدخلة من الشاشة، وفئات نقدية قابلة للضبط، وإعدادات مخرجات
-- (صف إجماليات السجل، تجميع بنود الحضور في القسيمة، حساب عمولة التحويل).
-- كل الفحوصات والبوابات معطّلة افتراضياً فلا يتغير أي سلوك قائم حتى
-- يفعّلها المستخدم من الشاشة؛ والبذور قيم قابلة للتعديل لا قيم مكودة.
--   payroll_check_rules        قاعدة لكل فحص/بوابة: تفعيل + شدّة
--     (warning تنبيه / blocking مانعة) + حدّان رقميان + نطاق التطبيق.
--   payroll_item_price_ranges  نطاق سعر وحدة لكل صنف يتغلب على العام.
--   payroll_output_settings    صف واحد: إجماليات السجل، تجميع بنود
--     الحضور في القسيمة واسم البند المجمّع، حساب مصروف عمولة التحويل.
--   payroll_payslip_group_items بنود المرتبات التي تُجمَّع في بند واحد.
--   payroll_cash_denominations فئات النقدية لتفصيل صرف النقدية.
--   payroll_payment_plan_lines خطة سداد الدورة: سطر لكل (موظف، طريقة)
--     بمبلغ وعمولة تحويل مدخلة — الطريقة لا تُفترض أبداً.
--   payroll_payments.transfer_fee / payment_plan_line_id لقطة العمولة
--     وسطر الخطة على الدفعة المنفذة.

CREATE TABLE IF NOT EXISTS payroll_check_rules (
    check_code varchar(50) PRIMARY KEY,
    phase varchar(20) NOT NULL,
    is_enabled boolean NOT NULL DEFAULT false,
    severity varchar(20) NOT NULL DEFAULT 'warning',
    threshold_value numeric(18,4),
    threshold_value2 numeric(18,4),
    applies_to varchar(20) NOT NULL DEFAULT 'executors',
    updated_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_check_rule_phase
        CHECK (phase IN ('pre_approval', 'pre_calculation')),
    CONSTRAINT ck_check_rule_severity
        CHECK (severity IN ('warning', 'blocking')),
    CONSTRAINT ck_check_rule_applies
        CHECK (applies_to IN ('executors', 'all_active'))
);
COMMENT ON TABLE payroll_check_rules IS
    'قواعد فحوصات المرتبات وبواباتها: تفعيل وشدّة وحدود من الشاشة (0288).';

-- بذور معطّلة كلها: التفعيل والحدود والشدّة من الشاشة.
INSERT INTO payroll_check_rules
    (check_code, phase, threshold_value, threshold_value2, applies_to) VALUES
    ('execution_without_revenue', 'pre_approval', 0, NULL, 'executors'),
    ('attendance_without_execution', 'pre_approval', 1, NULL, 'executors'),
    ('execution_without_attendance', 'pre_approval', 1, 0, 'executors'),
    ('unit_price_out_of_range', 'pre_approval', NULL, NULL, 'executors'),
    ('suspect_deductions', 'pre_approval', 50, 0, 'all_active'),
    ('gate_incomplete_punches', 'pre_calculation', 0, NULL, 'all_active'),
    ('gate_held_commissions', 'pre_calculation', 0, NULL, 'executors'),
    ('gate_missing_employee_data', 'pre_calculation', 0, NULL, 'all_active'),
    ('gate_precalc_verification', 'pre_calculation', NULL, NULL, 'executors')
ON CONFLICT (check_code) DO NOTHING;

CREATE TABLE IF NOT EXISTS payroll_item_price_ranges (
    item_id uuid PRIMARY KEY REFERENCES items(id) ON DELETE RESTRICT,
    min_price numeric(18,4),
    max_price numeric(18,4),
    is_enabled boolean NOT NULL DEFAULT true,
    updated_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_price_range_bounds CHECK (
        (min_price IS NULL OR min_price >= 0)
        AND (max_price IS NULL OR max_price >= 0)
        AND (min_price IS NULL OR max_price IS NULL OR max_price >= min_price)
        AND (min_price IS NOT NULL OR max_price IS NOT NULL))
);
COMMENT ON TABLE payroll_item_price_ranges IS
    'نطاق سعر وحدة التنفيذ لكل صنف — يتغلب على النطاق العام (0288).';

CREATE TABLE IF NOT EXISTS payroll_output_settings (
    id integer PRIMARY KEY CHECK (id = 1),
    show_register_totals boolean NOT NULL DEFAULT true,
    group_attendance_items boolean NOT NULL DEFAULT false,
    attendance_group_label_ar varchar(200) NOT NULL DEFAULT 'بنود الحضور',
    attendance_group_label_en varchar(200) NOT NULL DEFAULT 'Attendance items',
    transfer_fee_account_id uuid REFERENCES accounts(id) ON DELETE SET NULL,
    updated_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE payroll_output_settings IS
    'إعدادات مخرجات المرتبات: إجماليات السجل وتجميع القسيمة وحساب عمولة التحويل (0288).';
INSERT INTO payroll_output_settings (id) VALUES (1) ON CONFLICT (id) DO NOTHING;

CREATE TABLE IF NOT EXISTS payroll_payslip_group_items (
    payroll_item_id uuid PRIMARY KEY
        REFERENCES payroll_items(id) ON DELETE CASCADE,
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE payroll_payslip_group_items IS
    'بنود المرتبات المجمّعة في بند واحد بقسيمة الراتب عند تفعيل التجميع (0288).';

CREATE TABLE IF NOT EXISTS payroll_cash_denominations (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    value numeric(18,2) NOT NULL UNIQUE CHECK (value > 0),
    label_ar varchar(100),
    label_en varchar(100),
    sort_order integer NOT NULL DEFAULT 0,
    is_enabled boolean NOT NULL DEFAULT true,
    updated_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE payroll_cash_denominations IS
    'فئات النقدية لتفصيل صرف النقدية — قابلة للضبط من الشاشة (0288).';
INSERT INTO payroll_cash_denominations (value, sort_order) VALUES
    (200, 1), (100, 2), (50, 3), (20, 4), (10, 5),
    (5, 6), (1, 7), (0.50, 8), (0.25, 9)
ON CONFLICT (value) DO NOTHING;

CREATE TABLE IF NOT EXISTS payroll_payment_plan_lines (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    payroll_run_id uuid NOT NULL REFERENCES payroll_runs(id) ON DELETE CASCADE,
    employee_id uuid NOT NULL REFERENCES employees(id) ON DELETE RESTRICT,
    method_code varchar(50) NOT NULL,
    amount numeric(18,2) NOT NULL CHECK (amount > 0),
    transfer_fee numeric(18,2) NOT NULL DEFAULT 0 CHECK (transfer_fee >= 0),
    notes varchar(500),
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid,
    updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_payment_plan_run
    ON payroll_payment_plan_lines (payroll_run_id, employee_id);
COMMENT ON TABLE payroll_payment_plan_lines IS
    'خطة تقسيم طرق سداد الدورة لكل موظف مع عمولة تحويل مدخلة (0288).';

ALTER TABLE payroll_payments
    ADD COLUMN IF NOT EXISTS transfer_fee numeric(18,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS payment_plan_line_id uuid
        REFERENCES payroll_payment_plan_lines(id) ON DELETE SET NULL;
COMMENT ON COLUMN payroll_payments.transfer_fee IS
    'عمولة التحويل المدخلة في خطة السداد والمنفذة مع الدفعة (0288).';
