-- 0278 — تطبيق العملاء (Android): حساب دخول لكل رقم موبايل، مرتبط بسجل عميل أو أكثر (فرع لكل سجل).
-- الدخول برقم الموبايل + كلمة مرور يُصدرها الاستقبال (مؤقتة، تُغيَّر عند أول دخول).
-- جلسات التطبيق منفصلة تمامًا عن جلسات الموظفين: رمز عشوائي يُخزَّن مجزّأً (SHA-256) فقط.

CREATE TABLE IF NOT EXISTS customer_app_accounts (
    id                   uuid PRIMARY KEY,
    phone                varchar(30)  NOT NULL,
    password_hash        varchar(100) NOT NULL,
    must_change_password boolean      NOT NULL DEFAULT true,
    is_active            boolean      NOT NULL DEFAULT true,
    failed_attempts      integer      NOT NULL DEFAULT 0,
    locked_until         timestamptz  NULL,
    last_login_at        timestamptz  NULL,
    created_at           timestamptz  NOT NULL DEFAULT now(),
    created_by           uuid         NULL REFERENCES users(id),
    updated_at           timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ux_customer_app_accounts_phone UNIQUE (phone),
    CONSTRAINT ck_customer_app_accounts_phone CHECK (phone ~ '^[0-9]{8,15}$')
);

-- كل سجل عميل يرتبط بحساب واحد على الأكثر؛ الحساب الواحد قد يجمع سجلات العميل في أكثر من فرع.
CREATE TABLE IF NOT EXISTS customer_app_links (
    account_id  uuid        NOT NULL REFERENCES customer_app_accounts(id) ON DELETE CASCADE,
    customer_id uuid        NOT NULL REFERENCES customers(id) ON DELETE CASCADE,
    created_at  timestamptz NOT NULL DEFAULT now(),
    created_by  uuid        NULL REFERENCES users(id),
    PRIMARY KEY (account_id, customer_id),
    CONSTRAINT ux_customer_app_links_customer UNIQUE (customer_id)
);

CREATE TABLE IF NOT EXISTS customer_app_sessions (
    id           uuid PRIMARY KEY,
    account_id   uuid        NOT NULL REFERENCES customer_app_accounts(id) ON DELETE CASCADE,
    token_hash   char(64)    NOT NULL,
    created_at   timestamptz NOT NULL DEFAULT now(),
    expires_at   timestamptz NOT NULL,
    last_seen_at timestamptz NOT NULL DEFAULT now(),
    revoked_at   timestamptz NULL,
    ip           varchar(64) NULL,
    CONSTRAINT ux_customer_app_sessions_token UNIQUE (token_hash)
);
CREATE INDEX IF NOT EXISTS ix_customer_app_sessions_account ON customer_app_sessions (account_id);

-- إعدادات ما يظهر للعميل في التطبيق (صف واحد لكل شركة/قاعدة).
CREATE TABLE IF NOT EXISTS customer_app_settings (
    id         smallint PRIMARY KEY DEFAULT 1 CHECK (id = 1),
    config     jsonb       NOT NULL DEFAULT '{}'::jsonb,
    updated_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid        NULL REFERENCES users(id)
);
INSERT INTO customer_app_settings (id) VALUES (1) ON CONFLICT (id) DO NOTHING;
