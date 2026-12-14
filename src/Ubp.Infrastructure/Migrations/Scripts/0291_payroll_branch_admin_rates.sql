-- 0291 — نسبة الإدارة على تحصيل الفرع:
--   * payroll_branch_admin_rates: سطر لكل (موظف، فرع) بنسبة مئوية مستقلة.
--     أي عدد من المديرين على الفرع، كل واحد بنسبته، وكل نسبة تُحسب على كامل
--     تحصيل الفرع بلا تقسيم بينهم (مجموع النسب قد يتجاوز 100 — تحذير فقط).
--   * الفترة تاريخ إقفال الشفت (cashier_shifts.closed_at): الشفت المقفول لا
--     يتغير بعده، والشفت المفتوح يخرج من الحساب ويُنبَّه عنه.
--   * نسبة الإدارة تُقرأ كمتغير ADMIN_FEE_PERCENT من هذا الجدول (صفر لمن لا
--     سجل له)، والتحصيل من مزود branch_collection كمتغير BRANCH_COLLECTION_TOTAL.
--   * صيغة ADMIN_FEE_F بذرة خاملة: لا تُغيّر أي بند حتى تُربط بنسخة بند من
--     شاشة بنود المرتبات.
-- لا مساس بأي جدول أو صف قائم.

CREATE TABLE IF NOT EXISTS payroll_branch_admin_rates (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    employee_id uuid NOT NULL REFERENCES employees(id) ON DELETE RESTRICT,
    branch_id uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    percent numeric(9,4) NOT NULL,
    is_active boolean NOT NULL DEFAULT true,
    effective_from date,
    created_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid,
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_branch_admin_rate UNIQUE (employee_id, branch_id),
    CONSTRAINT ck_branch_admin_rate_percent CHECK (percent >= 0)
);
CREATE INDEX IF NOT EXISTS ix_branch_admin_rates_branch
    ON payroll_branch_admin_rates (branch_id) WHERE is_active;
CREATE INDEX IF NOT EXISTS ix_branch_admin_rates_employee
    ON payroll_branch_admin_rates (employee_id);
COMMENT ON TABLE payroll_branch_admin_rates IS
    'نسبة الإدارة لكل موظف على تحصيل فرعه — سطر مستقل لكل مدير، بلا حد لعددهم (0291).';
COMMENT ON COLUMN payroll_branch_admin_rates.percent IS
    'نسبة مئوية من كامل تحصيل الفرع (5 تعني 5٪) — بلا تقسيم بين مديري الفرع (0291).';
COMMENT ON COLUMN payroll_branch_admin_rates.effective_from IS
    'تاريخ سريان اختياري: النسبة تُقرأ لدورة نهايتها ≥ هذا التاريخ؛ الفراغ يعني سارية دائماً.';

INSERT INTO payroll_formulas (code, name_ar, expression)
VALUES ('ADMIN_FEE_F', 'نسبة الإدارة على تحصيل الفرع',
        'IF(ADMIN_FEE_PERCENT > 0, ROUND(BRANCH_COLLECTION_TOTAL * ADMIN_FEE_PERCENT / 100, 2), 0)')
ON CONFLICT (code) DO NOTHING;
