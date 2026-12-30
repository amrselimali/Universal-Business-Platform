-- 0377: تصنيفات صرف مرتبات يسميها صاحب المشروع بنفسه (عن طريق مدير الفرع
-- مثلًا) ويربط الموظفين بها لفلترة خطة الصرف الموحدة بها. التصنيف للفلترة
-- والعرض فقط: كل موظف يُصرف بطريقته المسجلة في ملفه كما هي، ولا يتغير
-- أي صرف أو قيد. الموظفون القائمون بلا تصنيف حتى يُربطوا.
CREATE TABLE IF NOT EXISTS payroll_payment_categories (
    id uuid PRIMARY KEY,
    name text NOT NULL,
    is_active boolean NOT NULL DEFAULT true,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
ALTER TABLE employees
    ADD COLUMN IF NOT EXISTS payment_category_id uuid
        REFERENCES payroll_payment_categories(id);
COMMENT ON COLUMN employees.payment_category_id IS
    'تصنيف صرف المرتبات للفلترة في خطة الصرف الموحدة فقط، لا يغيّر طريقة الصرف المسجلة';
