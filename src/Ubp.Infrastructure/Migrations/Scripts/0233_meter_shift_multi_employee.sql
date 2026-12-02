-- 0233 — تسوية فرق عدّاد الشفت لعدة موظفين: تسوية لكل (شفت، أصل، موظف)
DROP INDEX IF EXISTS ux_asset_meter_adjustments_shift_asset;

CREATE UNIQUE INDEX IF NOT EXISTS ux_asset_meter_adjustments_shift_asset_employee
    ON asset_meter_adjustments (shift_id, asset_id, employee_id)
    WHERE shift_id IS NOT NULL AND employee_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_asset_meter_adjustments_shift_asset
    ON asset_meter_adjustments (shift_id, asset_id) WHERE shift_id IS NOT NULL;
