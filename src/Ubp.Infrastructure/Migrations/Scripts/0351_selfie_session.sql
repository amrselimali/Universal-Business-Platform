-- جلسة سيلفي: دكتور افتراضي وصنف/تبويب سيلفي في الإعدادات العامة، وعلامة على حجز الموعد.
ALTER TABLE app_settings
    ADD COLUMN IF NOT EXISTS selfie_default_employee_id uuid REFERENCES employees(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS selfie_item_id uuid REFERENCES items(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS selfie_category_id uuid REFERENCES item_categories(id) ON DELETE SET NULL;
ALTER TABLE bookings ADD COLUMN IF NOT EXISTS is_selfie boolean NOT NULL DEFAULT false;
