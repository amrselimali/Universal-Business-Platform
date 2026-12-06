-- 0269 — التراكم الضريبي على مستوى الشخص بالرقم القومي
-- ---------------------------------------------------------------------------
-- payroll_tax_balances.national_id (NULL افتراضياً): عند وجود رقم قومي على ملف
-- الموظف يُحلّ الرصيد التراكمي به بدلاً من معرّف سجل الموظف، فيشترك سجلان
-- لنفس الشخص (نفس الرقم القومي) في رصيد تراكمي واحد. وبلا رقم قومي يبقى
-- التتبع لكل سجل كما قبل تماماً (fallback على employee_id).
-- التعبئة: من payroll_employee_profiles.national_id. إن وُجد سجلان لنفس الشخص
-- لهما رصيدان بنفس المفتاح المنطقي قبل الترقية، يُعبَّأ أقدمهما فقط ويبقى
-- الآخر NULL (يعمل لكل سجل) حتى لا يفشل الفهرس الفريد — بلا حذف أي صف.
-- الفهرس الفريد يمنع صفين لنفس الشخص+الفترة+النطاق+السياسة+المعاملة.
-- ---------------------------------------------------------------------------
ALTER TABLE payroll_tax_balances
    ADD COLUMN IF NOT EXISTS national_id varchar(50);

UPDATE payroll_tax_balances b
SET national_id = btrim(p.national_id)
FROM payroll_employee_profiles p
WHERE p.employee_id = b.employee_id
  AND p.national_id IS NOT NULL AND btrim(p.national_id) <> ''
  AND b.national_id IS NULL
  AND b.id = (
      SELECT b2.id
      FROM payroll_tax_balances b2
      JOIN payroll_employee_profiles p2 ON p2.employee_id = b2.employee_id
      WHERE btrim(p2.national_id) = btrim(p.national_id)
        AND b2.tax_period_id = b.tax_period_id
        AND b2.scope_type = b.scope_type
        AND b2.branch_id IS NOT DISTINCT FROM b.branch_id
        AND b2.policy_id IS NOT DISTINCT FROM b.policy_id
        AND b2.treatment_id IS NOT DISTINCT FROM b.treatment_id
      ORDER BY b2.id
      LIMIT 1
  );

CREATE UNIQUE INDEX IF NOT EXISTS ux_payroll_tax_balances_national
    ON payroll_tax_balances
    (national_id, tax_period_id, scope_type, branch_id, policy_id, treatment_id)
    WHERE national_id IS NOT NULL;
