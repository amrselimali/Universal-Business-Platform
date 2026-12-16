-- 0310 — تجميعات بنود تقارير المرتبات المحفوظة لكل مستخدم: أكثر من
-- عمود تجميع في سجل المرتبات (REGISTER) وأكثر من سطر تجميع في
-- قسيمة المرتب (PAYSLIP)، كل تجميع باسم وبنود متعددة، تُحمَّل
-- تلقائياً عند فتح الشاشة للمرات القادمة. عرض فقط — لا حساب ولا
-- دورة عمل تتغير، وبلا تجميعات يبقى العرض كما هو.
CREATE TABLE payroll_report_groupings (
    id         uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    user_id    uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    surface    varchar(20) NOT NULL
               CHECK (surface IN ('REGISTER', 'PAYSLIP')),
    name       varchar(150) NOT NULL DEFAULT '',
    item_codes text[] NOT NULL,
    sort_order integer NOT NULL DEFAULT 0,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_payroll_report_groupings_items
        CHECK (cardinality(item_codes) > 0)
);

CREATE INDEX ix_payroll_report_groupings_user_surface
    ON payroll_report_groupings (user_id, surface, sort_order);
