-- 0231 — تسوية فروق عدادات الأجهزة داخل الشفت: سعر افتراضي للوحدة + ربط التسوية بالشفت
--        + مفتاح «إيرادات تسويات العدادات» في إعدادات الحسابات
ALTER TABLE fixed_assets ADD COLUMN IF NOT EXISTS meter_unit_price numeric(18,2) NOT NULL DEFAULT 0;

ALTER TABLE asset_meter_adjustments ADD COLUMN IF NOT EXISTS shift_id uuid
    REFERENCES cashier_shifts(id) ON DELETE SET NULL;
ALTER TABLE asset_meter_adjustments ADD COLUMN IF NOT EXISTS source varchar(20) NOT NULL
    DEFAULT 'MANUAL';
ALTER TABLE asset_meter_adjustments DROP CONSTRAINT IF EXISTS ck_asset_meter_adjustment_source;
ALTER TABLE asset_meter_adjustments ADD CONSTRAINT ck_asset_meter_adjustment_source
    CHECK (source IN ('MANUAL', 'SHIFT'));

CREATE INDEX IF NOT EXISTS ix_asset_meter_adjustments_shift
    ON asset_meter_adjustments (shift_id) WHERE shift_id IS NOT NULL;
-- تسوية واحدة لكل (شفت، أصل): التعديل يُحدِّث التسوية القائمة ما دام قيدها مسودة.
CREATE UNIQUE INDEX IF NOT EXISTS ux_asset_meter_adjustments_shift_asset
    ON asset_meter_adjustments (shift_id, asset_id) WHERE shift_id IS NOT NULL;

INSERT INTO posting_default_types
    (key, module, party_type, is_required, sort_order, label_ar, label_en)
VALUES
    ('meter_adjustment_revenue', 'assets', NULL, false, 480,
     'حساب إيرادات تسويات عدادات الأجهزة', 'Asset meter adjustment revenue')
ON CONFLICT (key) DO NOTHING;
