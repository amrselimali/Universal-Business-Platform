-- 0249 — جدول سياسة السلف (صف واحد على مستوى الشركة) — البندان 8+9
-- ---------------------------------------------------------------------------
-- من خطة باقي دورة المرتبات. كل بند بحارس IF NOT EXISTS فيعمل على قاعدة
-- جديدة أو مُرقَّعة. القيم المزروعة قابلة للتعديل من قسم «سياسة السلف» في
-- شاشة السلف نفسها — لا ثوابت سلوك في الكود.
-- تنبيه تعارض محلول (القرار 3 يغلب نص الميجريشن في الخطة): نص الخطة يبذر
-- limit_scope = 'advance_only'، لكن قرار البند 8 رقم (3) ترشيحه (أ) «على
-- مجموع القائم (سلف + جزاءات مفتوحة)» — فالقيمة المزروعة هنا
-- 'total_outstanding' (النطاق التراكمي).

CREATE TABLE IF NOT EXISTS payroll_loan_settings (
    id                   uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    max_months           numeric(5,2) NOT NULL DEFAULT 3,
    max_amount           numeric(18,2),
    limit_basis          varchar(20) NOT NULL DEFAULT 'gross',
    allow_multiple_open  boolean NOT NULL DEFAULT false,
    limit_scope          varchar(20) NOT NULL DEFAULT 'total_outstanding',
    default_installments integer NOT NULL DEFAULT 3,
    default_every_months integer NOT NULL DEFAULT 1,
    first_due_in_months  integer NOT NULL DEFAULT 1,
    updated_by           uuid REFERENCES users(id) ON DELETE SET NULL,
    updated_at           timestamptz NOT NULL DEFAULT now(),
    CHECK (max_months > 0),
    CHECK (max_amount IS NULL OR max_amount > 0),
    CHECK (limit_basis IN ('gross', 'insurable')),
    CHECK (limit_scope IN ('total_outstanding', 'advance_only')),
    CHECK (default_installments BETWEEN 1 AND 120),
    CHECK (default_every_months BETWEEN 1 AND 12),
    CHECK (first_due_in_months BETWEEN 0 AND 12)
);

-- بذر الصف الواحد (مرة واحدة فقط):
-- حد 3 أشهر من الراتب الإجمالي، بلا سقف مطلق، على مجموع القائم
-- (سلف + جزاءات مفتوحة)، سلفة ثانية قائمة ممنوعة، وافتراضيات الخطة
-- التلقائية 3 أقساط كل شهر وأول استحقاق بعد شهر.
INSERT INTO payroll_loan_settings
    (max_months, max_amount, limit_basis, allow_multiple_open, limit_scope,
     default_installments, default_every_months, first_due_in_months)
SELECT 3, NULL, 'gross', false, 'total_outstanding', 3, 1, 1
WHERE NOT EXISTS (SELECT 1 FROM payroll_loan_settings);
