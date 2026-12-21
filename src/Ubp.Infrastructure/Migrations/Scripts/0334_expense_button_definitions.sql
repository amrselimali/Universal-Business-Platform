-- 0334 — أزرار مصروفات مخصصة من الإعدادات في شاشة «مصروفات تشغيلية».
-- صاحب المشروع يعرّف أزراره بنفسه (اسم الزر وحساب المصروف والخلايا الظاهرة
-- والقيم الافتراضية)، وضغط الزر يفتح سطر تسجيل في الشاشة بخلاياه فقط
-- وينشئ مستند مصروف تشغيلي عادي بنفس حساباته وترحيله مع الشفت.
-- لا أسماء أعمال مزروعة: الجدول يبدأ فارغاً فلا يتغير شيء عند التحديث.

CREATE TABLE IF NOT EXISTS expense_button_definitions (
    id                  uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    name                varchar(100) NOT NULL,
    account_id          uuid NOT NULL REFERENCES accounts(id) ON DELETE RESTRICT,
    sort_order          integer NOT NULL DEFAULT 0,
    is_active           boolean NOT NULL DEFAULT TRUE,
    show_date           boolean NOT NULL DEFAULT TRUE,
    show_description    boolean NOT NULL DEFAULT TRUE,
    show_amount         boolean NOT NULL DEFAULT TRUE,
    show_treasury       boolean NOT NULL DEFAULT TRUE,
    show_supplier       boolean NOT NULL DEFAULT FALSE,
    show_employee       boolean NOT NULL DEFAULT FALSE,
    show_item           boolean NOT NULL DEFAULT FALSE,
    show_quantity       boolean NOT NULL DEFAULT FALSE,
    show_unit_price     boolean NOT NULL DEFAULT FALSE,
    show_cost_center    boolean NOT NULL DEFAULT FALSE,
    show_notes          boolean NOT NULL DEFAULT FALSE,
    default_treasury_id uuid REFERENCES treasuries(id) ON DELETE SET NULL,
    default_supplier_id uuid REFERENCES suppliers(id) ON DELETE SET NULL,
    default_on_credit   boolean NOT NULL DEFAULT FALSE,
    default_description varchar(300),
    created_at          timestamptz NOT NULL DEFAULT now(),
    created_by          uuid REFERENCES users(id) ON DELETE SET NULL,
    updated_at          timestamptz,
    updated_by          uuid REFERENCES users(id) ON DELETE SET NULL
);

CREATE INDEX IF NOT EXISTS ix_expense_buttons_active_order
    ON expense_button_definitions (is_active, sort_order, name);

-- ربط مستند المصروف بالزر الذي أنشأه وبالموظف إن اختير في سطر التسجيل،
-- للعرض في الجدول الواحد والتتبع، دون أي أثر محاسبي.
ALTER TABLE operating_expenses
    ADD COLUMN IF NOT EXISTS custom_button_id uuid
        REFERENCES expense_button_definitions(id) ON DELETE SET NULL;
ALTER TABLE operating_expenses
    ADD COLUMN IF NOT EXISTS employee_id uuid
        REFERENCES employees(id) ON DELETE SET NULL;

COMMENT ON TABLE expense_button_definitions IS
    'أزرار مصروفات مخصصة يعرّفها صاحب المشروع من الإعدادات — 0334';
COMMENT ON COLUMN operating_expenses.custom_button_id IS
    'زر المصروف المخصص الذي أنشأ المستند إن وُجد — 0334';
COMMENT ON COLUMN operating_expenses.employee_id IS
    'الموظف المختار في سطر تسجيل الزر المخصص إن وُجد — 0334';
