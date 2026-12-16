-- 0309 — طريقة تسوية «صيانة الجهاز» لفرق عدّاد الأجهزة: نوع تحميل جديد MAINTENANCE
-- يُرحَّل افتراضيًا على الحساب المربوط بحساب إيرادات تسويات عدادات الأجهزة
-- (meter_adjustment_revenue) في إعدادات الحسابات، في شاشة تسوية العداد وزر
-- تسوية الفرق في شاشة الشفت. بلا قيم افتراضية جديدة: النوع اختياري ولا يغيّر
-- أي تسوية قائمة.
ALTER TABLE asset_meter_adjustments
    ALTER COLUMN charge_type TYPE varchar(20);
ALTER TABLE asset_meter_adjustments DROP CONSTRAINT IF EXISTS ck_asset_meter_adjustment_charge;
ALTER TABLE asset_meter_adjustments ADD CONSTRAINT ck_asset_meter_adjustment_charge
    CHECK (charge_type IN ('NONE', 'EMPLOYEE', 'ACCOUNT', 'MAINTENANCE'));
