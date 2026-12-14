-- أنواع إجازات بعلامة مدفوع/غير مدفوع: الإجازة المعتمدة غير المدفوعة تُخصم
-- تلقائياً في حساب الدورة بنفس أساس خصم الغياب. نوع غير معرّف هنا يبقى
-- مدفوعاً افتراضياً فلا يتغير سلوك الإجازات القائمة.
CREATE TABLE IF NOT EXISTS leave_types (
    code varchar(50) PRIMARY KEY,
    name varchar(200) NOT NULL DEFAULT '',
    is_paid boolean NOT NULL DEFAULT true,
    is_active boolean NOT NULL DEFAULT true,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
