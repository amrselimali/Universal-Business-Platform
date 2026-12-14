-- 0287 — المرحلة 2 (العمولات وأجر الجلسة): محرك عمولات تنفيذ قابل للضبط
-- بالكامل من شاشة «عمولات التنفيذ وأجر الجلسة» (/payroll/commissions).
-- كل شيء معطّل افتراضياً فلا يتغير أي حساب قائم حتى يفعّله المستخدم:
--   payroll_commission_settings  صف واحد: تفعيل المحرك + بند المرتبات الذي
--     يدخل مبلغ العمولة فيه (يُفعَّل للموظف من ملفه كبقية البنود) + إيقاف
--     عمولة غير المحصّل + علاقة مزوّد التنفيذ القائم (EXECUTION_TOTAL):
--     zero_when_commission يصفّر متغير المزوّد لمن دخلته عمولة المحرك حتى
--     لا يُحسب التنفيذ مرتين، وkeep يبقيه (مسؤولية المستخدم) + أساس الإيراد
--     (صافٍ/إجمالي) + سماح التحصيل + حارس أجر الجلسة مع المرتب.
--   payroll_commission_item_rules  قاعدة لكل صنف: طريقة الحساب (بالكمية /
--     بنسبة إيراد مركّبة / كلاهما) وأساس الكمية (كمية منفذة / وحدات عدّاد
--     مثل النبضات) ونسبة ربح الصنف ونسبة الموظف العامة وقيمة الوحدة العامة
--     واستبعاد صريح. النسب قيم مئوية (50 = 50٪).
--   payroll_commission_employee_exceptions  استثناء موظف على صنف: نسبة
--     و/أو قيمة وحدة خاصة تتغلب على العامة (الحقل الفارغ يقع على العام).
--   payroll_commission_entries  دفتر العمولة: صف واحد لكل سطر تنفيذ
--     (فريد) بلقطة حسابه وحالته: محتسبة في دورة / معلّقة لصنف غير مدرج /
--     معلّقة لعدم التحصيل / مستبعدة صراحة. الفرادة تمنع الحساب المزدوج،
--     والمعلّقة تُفرج في أول دورة بعد إدراج الصنف أو اكتمال التحصيل.
--   payroll_employee_expense_types  أنواع صرف الموظف (منها أجر الجلسة
--     بعلامة is_session_fee) بحساب مصروف — تُعرَّف من الشاشة.
--   payroll_employee_expenses  صرف مصروف موظف (أجر جلسة وغيره): قيد
--     مدين حساب النوع / دائن حساب الخزينة، بلا خصم من المرتب (ليس سلفة).

CREATE TABLE IF NOT EXISTS payroll_commission_settings (
    id integer PRIMARY KEY CHECK (id = 1),
    is_enabled boolean NOT NULL DEFAULT false,
    payroll_item_id uuid REFERENCES payroll_items(id) ON DELETE SET NULL,
    hold_uncollected_enabled boolean NOT NULL DEFAULT false,
    execution_provider_mode varchar(30) NOT NULL DEFAULT 'zero_when_commission',
    revenue_basis varchar(10) NOT NULL DEFAULT 'net',
    collection_tolerance numeric(18,2) NOT NULL DEFAULT 0,
    session_fee_guard_mode varchar(20) NOT NULL DEFAULT 'warning',
    updated_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_commission_provider_mode
        CHECK (execution_provider_mode IN ('zero_when_commission', 'keep')),
    CONSTRAINT ck_commission_revenue_basis CHECK (revenue_basis IN ('net', 'total')),
    CONSTRAINT ck_commission_tolerance CHECK (collection_tolerance >= 0),
    CONSTRAINT ck_commission_session_guard
        CHECK (session_fee_guard_mode IN ('off', 'warning', 'blocking'))
);
COMMENT ON TABLE payroll_commission_settings IS
    'إعدادات محرك عمولات التنفيذ وأجر الجلسة — معطّلة افتراضياً (0287).';
INSERT INTO payroll_commission_settings (id) VALUES (1) ON CONFLICT (id) DO NOTHING;

CREATE TABLE IF NOT EXISTS payroll_commission_item_rules (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    item_id uuid NOT NULL UNIQUE REFERENCES items(id) ON DELETE RESTRICT,
    method varchar(20) NOT NULL DEFAULT 'revenue',
    quantity_basis varchar(20) NOT NULL DEFAULT 'quantity',
    profit_percent numeric(9,4) NOT NULL DEFAULT 100,
    employee_percent numeric(9,4) NOT NULL DEFAULT 0,
    unit_value numeric(18,4) NOT NULL DEFAULT 0,
    is_excluded boolean NOT NULL DEFAULT false,
    is_active boolean NOT NULL DEFAULT true,
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid,
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_commission_rule_method
        CHECK (method IN ('quantity', 'revenue', 'both')),
    CONSTRAINT ck_commission_rule_qty_basis
        CHECK (quantity_basis IN ('quantity', 'meter_units')),
    CONSTRAINT ck_commission_rule_percents
        CHECK (profit_percent >= 0 AND employee_percent >= 0 AND unit_value >= 0)
);
COMMENT ON TABLE payroll_commission_item_rules IS
    'قاعدة عمولة صنف: طريقة + نسبة ربح + نسبة موظف عامة + قيمة وحدة عامة (0287).';

CREATE TABLE IF NOT EXISTS payroll_commission_employee_exceptions (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    employee_id uuid NOT NULL REFERENCES employees(id) ON DELETE RESTRICT,
    item_id uuid NOT NULL REFERENCES items(id) ON DELETE RESTRICT,
    employee_percent numeric(9,4),
    unit_value numeric(18,4),
    is_active boolean NOT NULL DEFAULT true,
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid,
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_commission_exception UNIQUE (employee_id, item_id),
    CONSTRAINT ck_commission_exception_value
        CHECK (employee_percent IS NOT NULL OR unit_value IS NOT NULL),
    CONSTRAINT ck_commission_exception_nonnegative
        CHECK ((employee_percent IS NULL OR employee_percent >= 0)
           AND (unit_value IS NULL OR unit_value >= 0))
);
COMMENT ON TABLE payroll_commission_employee_exceptions IS
    'استثناء نسبة/قيمة وحدة لموظف على صنف يتغلب على القاعدة العامة (0287).';

CREATE TABLE IF NOT EXISTS payroll_commission_entries (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    execution_line_id uuid NOT NULL UNIQUE
        REFERENCES booking_execution_lines(id) ON DELETE RESTRICT,
    employee_id uuid NOT NULL REFERENCES employees(id) ON DELETE RESTRICT,
    item_id uuid NOT NULL REFERENCES items(id) ON DELETE RESTRICT,
    booking_id uuid NOT NULL REFERENCES bookings(id) ON DELETE RESTRICT,
    branch_id uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    execution_date date NOT NULL,
    quantity numeric(18,4) NOT NULL DEFAULT 0,
    revenue numeric(18,2) NOT NULL DEFAULT 0,
    method varchar(20),
    profit_percent numeric(9,4),
    employee_percent numeric(9,4),
    unit_value numeric(18,4),
    amount numeric(18,2) NOT NULL DEFAULT 0,
    status varchar(30) NOT NULL DEFAULT 'held_unlisted',
    payroll_run_id uuid REFERENCES payroll_runs(id) ON DELETE SET NULL,
    included_at timestamptz,
    notes varchar(500),
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_commission_entry_status CHECK (status IN
        ('included', 'held_unlisted', 'held_uncollected', 'excluded'))
);
CREATE INDEX IF NOT EXISTS ix_commission_entries_employee_status
    ON payroll_commission_entries (employee_id, status, execution_date);
CREATE INDEX IF NOT EXISTS ix_commission_entries_status
    ON payroll_commission_entries (status, execution_date);
CREATE INDEX IF NOT EXISTS ix_commission_entries_run
    ON payroll_commission_entries (payroll_run_id) WHERE payroll_run_id IS NOT NULL;
COMMENT ON TABLE payroll_commission_entries IS
    'دفتر عمولات التنفيذ: صف فريد لكل سطر تنفيذ يمنع الازدواج ويحمل المعلّقات (0287).';

CREATE TABLE IF NOT EXISTS payroll_employee_expense_types (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    code varchar(40) NOT NULL UNIQUE,
    name_ar varchar(200) NOT NULL,
    name_en varchar(200),
    account_id uuid NOT NULL REFERENCES accounts(id) ON DELETE RESTRICT,
    is_session_fee boolean NOT NULL DEFAULT false,
    is_active boolean NOT NULL DEFAULT true,
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid,
    updated_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE payroll_employee_expense_types IS
    'أنواع صرف الموظف بحساب مصروف؛ is_session_fee = أجر جلسة (0287).';

CREATE TABLE IF NOT EXISTS payroll_employee_expenses (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    branch_id uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    doc_no varchar(40),
    doc_date date NOT NULL,
    employee_id uuid NOT NULL REFERENCES employees(id) ON DELETE RESTRICT,
    expense_type_id uuid NOT NULL
        REFERENCES payroll_employee_expense_types(id) ON DELETE RESTRICT,
    treasury_id uuid NOT NULL REFERENCES treasuries(id) ON DELETE RESTRICT,
    treasury_method_id uuid REFERENCES treasury_methods(id) ON DELETE RESTRICT,
    sessions_count numeric(18,4),
    unit_amount numeric(18,4),
    amount numeric(18,2) NOT NULL CHECK (amount > 0),
    status varchar(20) NOT NULL DEFAULT 'posted',
    journal_entry_id uuid REFERENCES journal_entries(id) ON DELETE SET NULL,
    notes varchar(500),
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    posted_at timestamptz,
    CONSTRAINT ck_employee_expense_status CHECK (status IN ('posted', 'cancelled')),
    CONSTRAINT ck_employee_expense_sessions
        CHECK ((sessions_count IS NULL OR sessions_count > 0)
           AND (unit_amount IS NULL OR unit_amount >= 0))
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_employee_expenses_no
    ON payroll_employee_expenses (branch_id, doc_no) WHERE doc_no IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_employee_expenses_employee_date
    ON payroll_employee_expenses (employee_id, doc_date);
COMMENT ON TABLE payroll_employee_expenses IS
    'صرف مصروف موظف (أجر جلسة وغيره) بقيد مصروف/خزينة بلا خصم مرتب (0287).';

-- نوع مصدر قيد صرف مصروف الموظف: قائمة 0285 حرفياً + employee_expense.
ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment',
                           'employee_penalty', 'treasury_shortage',
                           'booking_price_adjustment', 'payroll', 'payroll_payment',
                           'employee_session', 'booking_charge', 'purchase_return',
                           'employee_expense'));
