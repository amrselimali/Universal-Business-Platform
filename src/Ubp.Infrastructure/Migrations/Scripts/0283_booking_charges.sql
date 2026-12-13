-- 0283 — تحميل جلسة محجوزة على موظف / على حساب (سداد غير نقدي للخدمات المحجوزة):
--   * مستند تحميل مستقل لكل عملية: مدين حساب الموظف/الحساب المختار، دائن ذمم العميل
--     (customer_receivable) بنفس customer_id — بلا إيراد وبلا خزينة.
--   * سطر booking_payments مرتبط بالمستند ينقص مستحق العميل فورًا قبل الترحيل،
--     فكل قراءات المستحق القائمة تجمعه دون تعديل.
--   * القيد مسودة مربوط بالشفت المفتوح (shift_id) ويُرحَّل باعتماد مراجعة الشفت فقط.
--   * صف خصم المرتب (employee_penalties) يُنشأ عند اعتماد الشفت فقط، لا عند التحميل.

CREATE TABLE IF NOT EXISTS booking_charges (
    id                   uuid PRIMARY KEY,
    branch_id            uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    shift_id             uuid NOT NULL REFERENCES cashier_shifts(id) ON DELETE RESTRICT,
    booking_id           uuid NOT NULL REFERENCES bookings(id) ON DELETE RESTRICT,
    booking_line_id      uuid REFERENCES booking_lines(id) ON DELETE SET NULL,
    customer_id          uuid NOT NULL REFERENCES customers(id) ON DELETE RESTRICT,
    doc_no               varchar(40) NOT NULL,
    doc_date             date NOT NULL DEFAULT current_date,
    -- employee = تحميل على موظف (يُخصم من المرتب بعد اعتماد الشفت)،
    -- account  = تحميل على حساب مختار (بلا أثر مرتبات).
    charge_kind          varchar(20) NOT NULL,
    employee_id          uuid REFERENCES employees(id) ON DELETE RESTRICT,
    -- لقطة اسم الموظف وقت التحميل.
    employee_name        varchar(255),
    -- نوع حساب الموظف: جلسات موظفين / علاجي / جزائي — يحدد الحساب المدين الافتراضي.
    employee_charge_type varchar(20),
    -- لقطة الحسابين وقت التحميل (المدين من الافتراضيات/الاختيار، الدائن ذمم العميل).
    debit_account_id     uuid NOT NULL REFERENCES accounts(id) ON DELETE RESTRICT,
    credit_account_id    uuid NOT NULL REFERENCES accounts(id) ON DELETE RESTRICT,
    amount               numeric(18,2) NOT NULL CHECK (amount > 0),
    journal_entry_id     uuid REFERENCES journal_entries(id) ON DELETE SET NULL,
    penalty_id           uuid REFERENCES employee_penalties(id) ON DELETE SET NULL,
    status               varchar(20) NOT NULL DEFAULT 'draft',
    notes                text,
    created_by           uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at           timestamptz NOT NULL DEFAULT now(),
    updated_by           uuid REFERENCES users(id) ON DELETE SET NULL,
    updated_at           timestamptz,
    posted_by            uuid REFERENCES users(id) ON DELETE SET NULL,
    posted_at            timestamptz,
    CONSTRAINT ck_booking_charges_kind
        CHECK (charge_kind IN ('employee', 'account')),
    CONSTRAINT ck_booking_charges_employee_type
        CHECK (employee_charge_type IS NULL
               OR employee_charge_type IN ('employee_sessions', 'treatment', 'penalty')),
    CONSTRAINT ck_booking_charges_status
        CHECK (status IN ('draft', 'posted', 'cancelled')),
    CONSTRAINT ck_booking_charges_party
        CHECK ((charge_kind = 'employee' AND employee_id IS NOT NULL
                AND employee_name IS NOT NULL AND employee_charge_type IS NOT NULL)
               OR (charge_kind = 'account' AND employee_id IS NULL
                   AND employee_charge_type IS NULL)),
    CONSTRAINT ux_booking_charges_no UNIQUE (branch_id, doc_no)
);

CREATE INDEX IF NOT EXISTS ix_booking_charges_shift
    ON booking_charges (shift_id);
CREATE INDEX IF NOT EXISTS ix_booking_charges_booking
    ON booking_charges (booking_id);
CREATE INDEX IF NOT EXISTS ix_booking_charges_employee
    ON booking_charges (employee_id) WHERE employee_id IS NOT NULL;

COMMENT ON TABLE booking_charges IS
    'تحميل جلسة محجوزة على موظف/حساب — 0283. تحذير: لا يقرأ أي مزوّد مرتبات هذا الجدول؛ خصم المرتب من employee_penalties فقط (يُنشأ عند اعتماد الشفت).';

-- سطر سداد الحجز: مصدره سند قبض (voucher_id) أو مستند تحميل (booking_charge_id) — واحد فقط.
ALTER TABLE booking_payments ALTER COLUMN voucher_id DROP NOT NULL;
ALTER TABLE booking_payments
    ADD COLUMN IF NOT EXISTS booking_charge_id uuid
        REFERENCES booking_charges(id) ON DELETE RESTRICT;
ALTER TABLE booking_payments DROP CONSTRAINT IF EXISTS ck_booking_payments_source;
ALTER TABLE booking_payments ADD CONSTRAINT ck_booking_payments_source
    CHECK ((voucher_id IS NULL) <> (booking_charge_id IS NULL));
CREATE UNIQUE INDEX IF NOT EXISTS ux_booking_payments_charge_booking
    ON booking_payments (booking_charge_id, booking_id)
    WHERE booking_charge_id IS NOT NULL;

COMMENT ON COLUMN booking_payments.booking_charge_id IS
    'مستند التحميل مصدر السداد غير النقدي (بديل سند القبض) — 0283';

-- نوع مصدر القيد: قائمة 0280 حرفيًا + 'booking_charge' — 0283
ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment',
                           'employee_penalty', 'treasury_shortage',
                           'booking_price_adjustment', 'payroll', 'payroll_payment',
                           'employee_session', 'booking_charge'));

-- نوع جزاء جديد 'booking_charge' (توسيع قيد 0240 غير المسمّى — يُبحث باسمه الفعلي).
DO $$
DECLARE
    v_name text;
BEGIN
    SELECT conname INTO v_name
    FROM pg_constraint
    WHERE conrelid = 'employee_penalties'::regclass AND contype = 'c'
      AND pg_get_constraintdef(oid) LIKE '%kind%'
      AND conname <> 'ck_employee_penalties_kind'
    LIMIT 1;
    IF v_name IS NOT NULL THEN
        EXECUTE format('ALTER TABLE employee_penalties DROP CONSTRAINT %I', v_name);
    END IF;
END
$$;
ALTER TABLE employee_penalties DROP CONSTRAINT IF EXISTS ck_employee_penalties_kind;
ALTER TABLE employee_penalties ADD CONSTRAINT ck_employee_penalties_kind
    CHECK (kind IN ('complaint', 'shortage', 'treatment', 'manual', 'booking_charge'));

-- خصم واحد لكل تحميل: فريد جزئي على سطر القيد المدين — أساس idempotency اعتماد الشفت.
CREATE UNIQUE INDEX IF NOT EXISTS ux_employee_penalties_booking_charge
    ON employee_penalties (source_line_id)
    WHERE source_type = 'booking_charge';

-- حساب التحميل العلاجي على الموظف (اختياري: يرجع لحساب جزاءات الموظفين إن لم يُضبط).
INSERT INTO posting_default_types
    (key, module, party_type, is_required, sort_order, label_ar, label_en)
VALUES
    ('employee_treatment', 'sales', NULL, false, 501,
     'حساب التحميل العلاجي على الموظف (مدين — ذمم موظفين)',
     'Employee treatment charge account (debit - staff receivable)')
ON CONFLICT (key) DO NOTHING;
