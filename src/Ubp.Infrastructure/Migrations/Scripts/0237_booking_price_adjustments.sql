-- 0237 — تصحيح سعر بند خدمة محجوزة بعد التثبيت/المراجعة: مستند مستقل + قيد تسوية فرق
CREATE TABLE IF NOT EXISTS booking_price_adjustments (
    id               uuid          PRIMARY KEY,
    doc_no           varchar(40)   NOT NULL,
    booking_id       uuid          NOT NULL REFERENCES bookings(id) ON DELETE CASCADE,
    line_id          uuid          NOT NULL REFERENCES booking_lines(id) ON DELETE CASCADE,
    branch_id        uuid          NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    customer_id      uuid          NULL REFERENCES customers(id) ON DELETE RESTRICT,
    adjusted_at      date          NOT NULL,
    old_unit_price   numeric(18,4) NOT NULL CHECK (old_unit_price >= 0),
    new_unit_price   numeric(18,4) NOT NULL CHECK (new_unit_price >= 0),
    old_total        numeric(18,2) NOT NULL,
    new_total        numeric(18,2) NOT NULL,
    diff_amount      numeric(18,2) NOT NULL,
    reason           varchar(500)  NOT NULL,
    journal_entry_id uuid          NULL REFERENCES journal_entries(id) ON DELETE SET NULL,
    created_by       uuid          NULL REFERENCES users(id) ON DELETE SET NULL,
    created_at       timestamptz   NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_booking_price_adjustments_booking
    ON booking_price_adjustments (booking_id);
CREATE INDEX IF NOT EXISTS ix_booking_price_adjustments_line
    ON booking_price_adjustments (line_id);
CREATE INDEX IF NOT EXISTS ix_booking_price_adjustments_journal
    ON booking_price_adjustments (journal_entry_id);
CREATE INDEX IF NOT EXISTS ix_booking_price_adjustments_customer
    ON booking_price_adjustments (customer_id);

-- نوع مصدر جديد لقيود تصحيح سعر الخدمات المحجوزة
ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment',
                           'employee_penalty', 'treasury_shortage',
                           'booking_price_adjustment'));
