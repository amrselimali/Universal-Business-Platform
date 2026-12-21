-- 0338 — تعريف إظهار أزرار شاشة مصروفات تشغيلية الحالية في الإعدادات:
-- مصروف، تسليم نقدية، صرف سلفة، تحويل صنف، مرتجعات مشتريات.
-- الافتراضي ظاهر كما هو الآن حتى لا يختفي شيء عند التحديث، وإطفاء زر
-- يخفيه وسطر تسجيله من الشاشة دون مساس ببيانات أو حسابات أو صلاحيات.

ALTER TABLE app_settings
    ADD COLUMN IF NOT EXISTS show_expense_button boolean NOT NULL DEFAULT TRUE,
    ADD COLUMN IF NOT EXISTS show_cash_handover_button boolean NOT NULL DEFAULT TRUE,
    ADD COLUMN IF NOT EXISTS show_employee_advance_button boolean NOT NULL DEFAULT TRUE,
    ADD COLUMN IF NOT EXISTS show_item_transfer_button boolean NOT NULL DEFAULT TRUE,
    ADD COLUMN IF NOT EXISTS show_purchase_return_button boolean NOT NULL DEFAULT TRUE;
