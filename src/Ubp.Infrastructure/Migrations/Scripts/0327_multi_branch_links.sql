-- 0327 — ربط الفروع المتعددة للموظف وللدكتور الخارجي
-- employees.branch_id يبقى الفرع الأساسي (المرتبات والحضور والكود
-- والتقارير الإدارية). employee_branches فروع العمل المرتبطة كلها
-- بما فيها الأساسي، لقوائم التنفيذ والعمليات. موظف الشركة بلا فرع
-- أساسي وبلا روابط يبقى ظاهراً في كل الفروع كما كان؛ ربطه بفروع
-- محددة صراحة يقصره عليها.
CREATE TABLE IF NOT EXISTS employee_branches (
    employee_id uuid NOT NULL REFERENCES employees(id) ON DELETE CASCADE,
    branch_id   uuid NOT NULL REFERENCES branches(id) ON DELETE CASCADE,
    created_at  timestamptz NOT NULL DEFAULT now(),
    created_by  uuid,
    PRIMARY KEY (employee_id, branch_id)
);
CREATE INDEX IF NOT EXISTS ix_employee_branches_branch
    ON employee_branches (branch_id, employee_id);

INSERT INTO employee_branches (employee_id, branch_id)
SELECT id, branch_id FROM employees WHERE branch_id IS NOT NULL
ON CONFLICT DO NOTHING;

-- الدكتور الخارجي (عميل): فروع محددة متعددة بدل فرع واحد؛ نطاق
-- «شركة» (scope_type='COMPANY') يبقى لكل الفروع بلا روابط.
CREATE TABLE IF NOT EXISTS customer_branches (
    customer_id uuid NOT NULL REFERENCES customers(id) ON DELETE CASCADE,
    branch_id   uuid NOT NULL REFERENCES branches(id) ON DELETE CASCADE,
    created_at  timestamptz NOT NULL DEFAULT now(),
    created_by  uuid,
    PRIMARY KEY (customer_id, branch_id)
);
CREATE INDEX IF NOT EXISTS ix_customer_branches_branch
    ON customer_branches (branch_id, customer_id);

INSERT INTO customer_branches (customer_id, branch_id)
SELECT id, branch_id FROM customers
WHERE branch_id IS NOT NULL AND scope_type <> 'COMPANY'
ON CONFLICT DO NOTHING;

COMMENT ON TABLE employee_branches IS
    'فروع عمل الموظف المرتبطة (تشمل الأساسي employees.branch_id) — 0327';
COMMENT ON TABLE customer_branches IS
    'فروع العميل/الدكتور الخارجي المحددة؛ نطاق الشركة بلا روابط — 0327';
