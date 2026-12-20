-- 0318 — لقطة رصيد عملاء تقرير الشفت.
-- عند إغلاق الشفت تُحفظ داخل معاملة الإغلاق لقطة رصيد كل عميل ظاهر في
-- تقريره (فرع الشفت، بنفس منطق شاشة الخدمات المحجوزة) فترى المراجعة وAudit
-- رصيد الإغلاق نفسه ولا يدخل عليه شغل الشفت التالي. الشفت المفتوح يعرض
-- رصيداً حياً. إعادة الفتح تجعل اللقطة جيلاً سابقاً غير حالي بلا حذف،
-- وإعادة الإغلاق تنشئ جيلاً جديداً. الشفت القديم المغلق بلا لقطة تُحفظ له
-- لقطة من الرصيد الحالي عند أول فتح لتقريره بعد التحديث (source =
-- 'legacy_first_open' وcaptured_at هو وقت الحفظ الفعلي، لا وقت إغلاقه).
CREATE TABLE IF NOT EXISTS shift_customer_balance_snapshots (
    id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    shift_id        uuid NOT NULL REFERENCES cashier_shifts(id) ON DELETE CASCADE,
    customer_id     uuid NOT NULL REFERENCES customers(id) ON DELETE RESTRICT,
    branch_id       uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    customer_name   varchar(300) NOT NULL,
    branch_name     varchar(300) NOT NULL,
    generation      integer NOT NULL CHECK (generation > 0),
    is_current      boolean NOT NULL DEFAULT true,
    source          varchar(20) NOT NULL
                    CHECK (source IN ('close', 'legacy_first_open')),
    shift_closed_at timestamptz,
    captured_at     timestamptz NOT NULL DEFAULT now(),
    captured_by     uuid REFERENCES users(id) ON DELETE SET NULL,
    total_unpaid    numeric(18,2) NOT NULL DEFAULT 0,
    created_at      timestamptz NOT NULL DEFAULT now()
);

-- لقطة حالية واحدة فقط لكل عميل داخل الشفت؛ الأجيال السابقة محفوظة للتتبع.
CREATE UNIQUE INDEX IF NOT EXISTS ux_shift_customer_balance_current
    ON shift_customer_balance_snapshots (shift_id, customer_id)
    WHERE is_current;

CREATE INDEX IF NOT EXISTS ix_shift_customer_balance_shift
    ON shift_customer_balance_snapshots (shift_id, generation);
CREATE INDEX IF NOT EXISTS ix_shift_customer_balance_customer
    ON shift_customer_balance_snapshots (customer_id);
CREATE INDEX IF NOT EXISTS ix_shift_customer_balance_branch
    ON shift_customer_balance_snapshots (branch_id);

-- تفاصيل سطور الحجوزات المكونة للقطة، للمطابقة والتدقيق سطراً سطراً.
CREATE TABLE IF NOT EXISTS shift_customer_balance_snapshot_lines (
    id                uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    snapshot_id       uuid NOT NULL
                      REFERENCES shift_customer_balance_snapshots(id) ON DELETE CASCADE,
    booking_id        uuid NOT NULL,
    booking_no        varchar(30),
    booking_date      date,
    booking_line_id   uuid NOT NULL,
    item_id           uuid NOT NULL,
    item_code         varchar(100) NOT NULL DEFAULT '',
    item_name         varchar(300) NOT NULL,
    unit_price        numeric(18,9) NOT NULL DEFAULT 0,
    remaining_qty     numeric(18,4) NOT NULL DEFAULT 0,
    uncollected_amount numeric(18,2) NOT NULL DEFAULT 0,
    overpaid_amount   numeric(18,2) NOT NULL DEFAULT 0,
    due_to_customer   numeric(18,2) NOT NULL DEFAULT 0,
    unpaid_amount     numeric(18,2) NOT NULL DEFAULT 0
);

CREATE INDEX IF NOT EXISTS ix_shift_customer_balance_lines_snapshot
    ON shift_customer_balance_snapshot_lines (snapshot_id);

COMMENT ON TABLE shift_customer_balance_snapshots IS
    'لقطة رصيد عملاء تقرير الشفت عند الإغلاق، أو الحالي عند أول فتح لشفت قديم — 0318.';
COMMENT ON TABLE shift_customer_balance_snapshot_lines IS
    'سطور حجوزات لقطة رصيد عملاء الشفت للمطابقة والتدقيق — 0318.';
