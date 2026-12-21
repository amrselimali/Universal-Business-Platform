-- 0343 — إصلاح رابط فرع العميل الناقص بعد إنشاء عميل برصيد افتتاحي.
-- مسار الرصيد الافتتاحي كان يحفظ customers.branch_id دون رابط في
-- customer_branches، فيظهر العميل في الخدمات المحجوزة بفرع الحجز ولا
-- يظهر في بحث العملاء أو حجز الموعد أو نقطة البيع. نضيف الرابط الناقص
-- لفرع العميل الأساسي فقط، دون تكرار رابط قائم ودون مساس نطاق الشركة.
INSERT INTO customer_branches (customer_id, branch_id)
SELECT id, branch_id
FROM customers
WHERE branch_id IS NOT NULL
  AND scope_type <> 'COMPANY'
ON CONFLICT DO NOTHING;
