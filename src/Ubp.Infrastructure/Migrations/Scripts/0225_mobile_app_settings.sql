-- 0225 — إعدادات أبلكيشن الموبايل للموظفين: الشاشات الظاهرة وأعمدة كل شاشة وترتيبها والعمليات المتاحة.
-- صف واحد لكل شركة (قاعدة). القيم الافتراضية تُطبَّق من الكود (MobileAppCatalog) عند غياب الإعداد.
CREATE TABLE IF NOT EXISTS mobile_app_settings (
    id         smallint PRIMARY KEY DEFAULT 1 CHECK (id = 1),
    config     jsonb       NOT NULL DEFAULT '{}'::jsonb,
    updated_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid        NULL REFERENCES users(id)
);
INSERT INTO mobile_app_settings (id) VALUES (1) ON CONFLICT (id) DO NOTHING;
