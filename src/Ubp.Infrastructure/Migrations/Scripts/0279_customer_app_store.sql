-- 0279 — تطبيق العملاء: طلبات الحجز والشراء، كتالوج الباقات والكروت، العروض، حاسبة الليزر، الإحالة.
-- الطلبات لا تُنشئ حجزًا ولا قيدًا: الاستقبال يراجعها من شاشة «طلبات التطبيق» ويُنشئ الحجز بالطريقة المعتادة.
-- الدفع في الفرع فقط في هذه المرحلة.

-- كتالوج ما يُعرض للبيع في التطبيق (باقة أو كارت مدفوع مقدمًا).
CREATE TABLE IF NOT EXISTS customer_app_catalog (
    id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    kind          varchar(10)   NOT NULL CHECK (kind IN ('package','card')),
    title         varchar(150)  NOT NULL,
    description   varchar(1000) NULL,
    item_id       uuid          NULL REFERENCES items(id) ON DELETE SET NULL,
    quantity      numeric(18,2) NOT NULL DEFAULT 1 CHECK (quantity > 0),
    price         numeric(18,2) NOT NULL CHECK (price >= 0),
    old_price     numeric(18,2) NULL CHECK (old_price IS NULL OR old_price >= 0),
    validity_days integer       NULL CHECK (validity_days IS NULL OR validity_days > 0),
    shareable     boolean       NOT NULL DEFAULT false,
    is_active     boolean       NOT NULL DEFAULT true,
    sort_order    integer       NOT NULL DEFAULT 0,
    created_at    timestamptz   NOT NULL DEFAULT now(),
    created_by    uuid          NULL REFERENCES users(id) ON DELETE SET NULL,
    updated_at    timestamptz   NOT NULL DEFAULT now(),
    updated_by    uuid          NULL REFERENCES users(id) ON DELETE SET NULL
);
CREATE INDEX IF NOT EXISTS ix_customer_app_catalog_item       ON customer_app_catalog (item_id);
CREATE INDEX IF NOT EXISTS ix_customer_app_catalog_created_by ON customer_app_catalog (created_by);
CREATE INDEX IF NOT EXISTS ix_customer_app_catalog_updated_by ON customer_app_catalog (updated_by);

-- العروض: تظهر في التطبيق بين تاريخي البداية والنهاية، مع عدّاد تنازلي.
CREATE TABLE IF NOT EXISTS customer_app_offers (
    id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    title       varchar(150)  NOT NULL,
    body        varchar(1000) NULL,
    catalog_id  uuid          NULL REFERENCES customer_app_catalog(id) ON DELETE SET NULL,
    price       numeric(18,2) NULL CHECK (price IS NULL OR price >= 0),
    old_price   numeric(18,2) NULL CHECK (old_price IS NULL OR old_price >= 0),
    starts_at   timestamptz   NOT NULL,
    ends_at     timestamptz   NOT NULL,
    min_tier    varchar(10)   NULL CHECK (min_tier IS NULL OR min_tier IN ('silver','gold','platinum')),
    is_active   boolean       NOT NULL DEFAULT true,
    created_at  timestamptz   NOT NULL DEFAULT now(),
    created_by  uuid          NULL REFERENCES users(id) ON DELETE SET NULL,
    CONSTRAINT ck_customer_app_offers_range CHECK (ends_at > starts_at)
);
CREATE INDEX IF NOT EXISTS ix_customer_app_offers_catalog    ON customer_app_offers (catalog_id);
CREATE INDEX IF NOT EXISTS ix_customer_app_offers_created_by ON customer_app_offers (created_by);
CREATE INDEX IF NOT EXISTS ix_customer_app_offers_window     ON customer_app_offers (ends_at) WHERE is_active;

-- مناطق حاسبة الليزر: عدد البلصات التقريبي لكل منطقة؛ سعر البلص في إعدادات التطبيق.
CREATE TABLE IF NOT EXISTS customer_app_laser_areas (
    id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    name        varchar(100) NOT NULL,
    pulses      integer      NOT NULL CHECK (pulses > 0),
    sort_order  integer      NOT NULL DEFAULT 0,
    is_active   boolean      NOT NULL DEFAULT true,
    CONSTRAINT ux_customer_app_laser_areas_name UNIQUE (name)
);

-- طلبات العميل من التطبيق (حجز موعد أو شراء باقة/كارت/عرض) — تُراجع من الاستقبال.
CREATE TABLE IF NOT EXISTS customer_app_requests (
    id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    kind            varchar(10)   NOT NULL CHECK (kind IN ('booking','purchase')),
    account_id      uuid          NOT NULL REFERENCES customer_app_accounts(id) ON DELETE CASCADE,
    customer_id     uuid          NOT NULL REFERENCES customers(id) ON DELETE CASCADE,
    branch_id       uuid          NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    catalog_id      uuid          NULL REFERENCES customer_app_catalog(id) ON DELETE SET NULL,
    offer_id        uuid          NULL REFERENCES customer_app_offers(id) ON DELETE SET NULL,
    service_text    varchar(200)  NULL,
    requested_start timestamptz   NULL,
    notes           varchar(500)  NULL,
    status          varchar(10)   NOT NULL DEFAULT 'pending'
                    CHECK (status IN ('pending','confirmed','rejected','cancelled')),
    staff_note      varchar(500)  NULL,
    handled_by      uuid          NULL REFERENCES users(id) ON DELETE SET NULL,
    handled_at      timestamptz   NULL,
    created_at      timestamptz   NOT NULL DEFAULT now(),
    CONSTRAINT ck_customer_app_requests_booking CHECK (kind <> 'booking' OR requested_start IS NOT NULL)
);
CREATE INDEX IF NOT EXISTS ix_customer_app_requests_account    ON customer_app_requests (account_id);
CREATE INDEX IF NOT EXISTS ix_customer_app_requests_customer   ON customer_app_requests (customer_id);
CREATE INDEX IF NOT EXISTS ix_customer_app_requests_branch     ON customer_app_requests (branch_id, status);
CREATE INDEX IF NOT EXISTS ix_customer_app_requests_catalog    ON customer_app_requests (catalog_id);
CREATE INDEX IF NOT EXISTS ix_customer_app_requests_offer      ON customer_app_requests (offer_id);
CREATE INDEX IF NOT EXISTS ix_customer_app_requests_handled_by ON customer_app_requests (handled_by);

-- الإحالة: كود ثابت لكل حساب، وقائمة بمن دعاهم العميل (المكافأة يقررها الاستقبال يدويًا).
ALTER TABLE customer_app_accounts ADD COLUMN IF NOT EXISTS referral_code varchar(12) NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_customer_app_accounts_referral
    ON customer_app_accounts (referral_code) WHERE referral_code IS NOT NULL;

CREATE TABLE IF NOT EXISTS customer_app_referrals (
    id             uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    account_id     uuid         NOT NULL REFERENCES customer_app_accounts(id) ON DELETE CASCADE,
    friend_name    varchar(100) NOT NULL,
    friend_phone   varchar(30)  NOT NULL CHECK (friend_phone ~ '^[0-9]{8,15}$'),
    status         varchar(10)  NOT NULL DEFAULT 'pending'
                   CHECK (status IN ('pending','joined','rewarded','rejected')),
    handled_by     uuid         NULL REFERENCES users(id) ON DELETE SET NULL,
    handled_at     timestamptz  NULL,
    created_at     timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ux_customer_app_referrals_friend UNIQUE (friend_phone)
);
CREATE INDEX IF NOT EXISTS ix_customer_app_referrals_account    ON customer_app_referrals (account_id);
CREATE INDEX IF NOT EXISTS ix_customer_app_referrals_handled_by ON customer_app_referrals (handled_by);

-- فهارس ناقصة على أعمدة الربط في جداول 0278.
CREATE INDEX IF NOT EXISTS ix_customer_app_accounts_created_by ON customer_app_accounts (created_by);
CREATE INDEX IF NOT EXISTS ix_customer_app_links_created_by    ON customer_app_links (created_by);
CREATE INDEX IF NOT EXISTS ix_customer_app_settings_updated_by ON customer_app_settings (updated_by);
