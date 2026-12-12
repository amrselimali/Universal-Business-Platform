-- 0280 — جلسات الموظفين في نقطة البيع:
--   * مستند جلسة مستقل لكل (موظف + خدمة + كمية) يُسجَّل فورًا مع الفاتورة/الشفت.
--   * الحساب المدين = حساب جلسات الموظفين المربوط في إعدادات الحسابات (مفتاح employee_sessions).
--   * القيد يُنشأ مسودة مرتبطًا بالشفت (shift_id) فلا يصل للأستاذ إلا عند اعتماد المراجعة.
--   * التحصيل = المبلغ المسجل على حساب الموظف (ليس نقدية ولا يمس أي خزينة).

CREATE TABLE IF NOT EXISTS employee_sessions (
    id                uuid PRIMARY KEY,
    branch_id         uuid NOT NULL REFERENCES branches(id),
    shift_id          uuid REFERENCES cashier_shifts(id) ON DELETE SET NULL,
    booking_id        uuid REFERENCES bookings(id) ON DELETE SET NULL,
    customer_id       uuid REFERENCES customers(id) ON DELETE SET NULL,
    -- رقم جلسة الفاتورة الحالية في نقطة البيع (قبل الحفظ) — يجمع سطور نفس الفاتورة.
    cart_token        uuid,
    doc_no            varchar(40),
    session_date      date NOT NULL DEFAULT current_date,
    employee_id       uuid NOT NULL REFERENCES employees(id),
    -- لقطة اسم الموظف وقت التسجيل (الموظف قد يُعاد تسميته أو يُوقف لاحقًا).
    employee_name     varchar(255) NOT NULL,
    item_id           uuid NOT NULL REFERENCES items(id),
    -- لقطة اسم الخدمة وقت التسجيل.
    item_name         varchar(255) NOT NULL,
    unit_id           uuid NOT NULL REFERENCES units(id),
    quantity          numeric(18,4) NOT NULL CHECK (quantity > 0),
    unit_price        numeric(18,9) NOT NULL CHECK (unit_price >= 0),
    tax_rate          numeric(9,4)  NOT NULL DEFAULT 0,
    price_includes_tax boolean NOT NULL DEFAULT false,
    net_amount        numeric(18,2) NOT NULL,
    tax_amount        numeric(18,2) NOT NULL DEFAULT 0,
    total_amount      numeric(18,2) NOT NULL,
    -- الحساب المدين وقت التسجيل (من إعدادات الحسابات) — يُحفظ للتدقيق والمطابقة.
    account_id        uuid NOT NULL REFERENCES accounts(id),
    journal_entry_id  uuid REFERENCES journal_entries(id) ON DELETE SET NULL,
    status            varchar(20) NOT NULL DEFAULT 'draft',
    notes             text,
    created_by        uuid REFERENCES users(id),
    created_at        timestamptz NOT NULL DEFAULT now(),
    updated_by        uuid REFERENCES users(id),
    updated_at        timestamptz,
    CONSTRAINT ck_employee_sessions_status
        CHECK (status IN ('draft', 'posted', 'cancelled'))
);

CREATE INDEX IF NOT EXISTS ix_employee_sessions_shift
    ON employee_sessions (shift_id);
CREATE INDEX IF NOT EXISTS ix_employee_sessions_booking
    ON employee_sessions (booking_id) WHERE booking_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_employee_sessions_branch_created
    ON employee_sessions (branch_id, created_at);
CREATE INDEX IF NOT EXISTS ix_employee_sessions_cart
    ON employee_sessions (cart_token) WHERE cart_token IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_employee_sessions_employee
    ON employee_sessions (employee_id);

COMMENT ON TABLE employee_sessions IS
    'جلسات الموظفين من نقطة البيع: مدين على حساب الموظف / دائن إيراد وضريبة — قيد مسودة يُرحَّل مع اعتماد الشفت — 0280';

-- نوع مصدر القيد: قائمة 0245 + 'employee_session' — 0280
ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment',
                           'employee_penalty', 'treasury_shortage',
                           'booking_price_adjustment', 'payroll', 'payroll_payment',
                           'employee_session'));

INSERT INTO posting_default_types
    (key, module, party_type, is_required, sort_order, label_ar, label_en)
VALUES
    ('employee_sessions', 'sales', NULL, false, 500,
     'حساب جلسات الموظفين (مدين — ذمم موظفين)',
     'Employee sessions account (debit - staff receivable)')
ON CONFLICT (key) DO NOTHING;
