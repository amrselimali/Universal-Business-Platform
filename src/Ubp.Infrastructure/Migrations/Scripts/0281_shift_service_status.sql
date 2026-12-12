-- 0281 — تقرير الشفت: حالة سداد الخدمات المحجوزة (مسدد / غير مسدد)
-- ---------------------------------------------------------------------------
-- * shift_service_status: لقطة مجمَّدة لحالة سداد كل بند خدمة محجوز عند **الإغلاق
--   المبدئي** للشفت (الخدمة، تاريخ الشراء، الكمية المتبقية، سعر الوحدة، المستحق
--   على العميل، مسدد/غير مسدد). بعد الإغلاق يقرأ التقرير اللقطة ولا يعيد الحساب.
-- * الخدمات غير المسددة تُعرض في قسم الملاحظات أسفل تقرير الشفت (غير قابلة للتعديل)،
--   ثم تُعرض ملاحظات المستخدم بعدها وتُقفل مع الإغلاق.

CREATE TABLE IF NOT EXISTS shift_service_status (
    id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    shift_id        uuid NOT NULL REFERENCES cashier_shifts(id) ON DELETE CASCADE,
    booking_line_id uuid NOT NULL REFERENCES booking_lines(id) ON DELETE CASCADE,
    booking_id      uuid NOT NULL REFERENCES bookings(id) ON DELETE CASCADE,
    customer_name   varchar(255),
    item_name       varchar(255),
    employee_name   varchar(255),
    purchase_date   date,
    remaining_qty   numeric(18,4) NOT NULL DEFAULT 0,
    unit_price      numeric(18,4) NOT NULL DEFAULT 0,
    remaining_value numeric(18,2) NOT NULL DEFAULT 0,
    due_amount      numeric(18,2) NOT NULL DEFAULT 0,
    is_paid         boolean NOT NULL DEFAULT false,
    frozen_at       timestamptz NOT NULL DEFAULT now(),
    frozen_by       uuid REFERENCES users(id) ON DELETE SET NULL,
    CONSTRAINT ux_shift_service_status UNIQUE (shift_id, booking_line_id)
);

CREATE INDEX IF NOT EXISTS ix_shift_service_status_shift
    ON shift_service_status (shift_id);

COMMENT ON TABLE shift_service_status IS
    'لقطة حالة سداد الخدمات المحجوزة عند الإغلاق المبدئي للشفت — 0281';

