-- 0228 — اعتماد فروق مركز الترحيل والمطابقات (مبرَّرة بملاحظة + مستخدم + تاريخ)
-- التفريق يتم لكل بُعد (حساب/مطابقة/خزينة) وفترة، ويُربط بالمبلغ المعتمد:
-- إن تغيّر الفرق لاحقًا لا يُعدّ معتمدًا تلقائيًا (يظهر كفرق جديد بجانب الاعتماد السابق).
CREATE TABLE IF NOT EXISTS posting_center_difference_acks (
    id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    scope_kind      varchar(20) NOT NULL
                    CHECK (scope_kind IN ('account', 'check', 'treasury')),
    -- مفتاح البُعد: معرّف الحساب/الخزينة كنص، أو key المطابقة (stock/customers/suppliers)
    scope_key       varchar(60) NOT NULL,
    -- صفر-UUID = كل الفروع (الفلاتر الفارغة تُخزَّن كقيم محايدة لتمكين الفهرس الفريد)
    branch_id       uuid NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
    period_from     date NOT NULL DEFAULT '0001-01-01',
    period_to       date NOT NULL DEFAULT '9999-12-31',
    difference      numeric(18,2) NOT NULL,
    note            varchar(300),
    acknowledged_by uuid REFERENCES users(id) ON DELETE SET NULL,
    acknowledged_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_pca_scope UNIQUE
        (scope_kind, scope_key, branch_id, period_from, period_to)
);

CREATE INDEX IF NOT EXISTS ix_pca_branch ON posting_center_difference_acks (branch_id);
