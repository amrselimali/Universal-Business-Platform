-- 0354 — شاشة «عملاء فيس بوك»: تسجيل ومتابعة فقط لعملاء قادمين من فيس بوك.
-- منفصلون تمامًا عن العملاء العاديين: لا يظهرون في أي شاشة أخرى إلا بعد
-- التكويد كعميل عادي وربط السطر به (customer_id). سطر واحد لكل رقم تليفون
-- (قيد فريد)، وكل تحديث يُحفظ في سجل تاريخي بقيمته وتاريخه ومستخدمه.
-- الشاشة بلا صلاحية جديدة: تعمل بصلاحية حجز موعد ومتابعات العملاء الحالية
-- نفسها (أيٌّ منهما يكفي) وتظهر تحت متابعات العملاء في القائمة، بلا منح جديد.
CREATE TABLE IF NOT EXISTS facebook_customers (
    id uuid PRIMARY KEY,
    name varchar(255) NOT NULL,
    phone varchar(50) NOT NULL,
    branch_id uuid NOT NULL REFERENCES branches(id),
    interested_service varchar(255),
    status varchar(20) NOT NULL DEFAULT 'interested'
        CHECK (status IN ('interested', 'closed', 'converted')),
    notes text,
    registered_at date NOT NULL DEFAULT CURRENT_DATE,
    customer_id uuid REFERENCES customers(id),
    created_at timestamptz NOT NULL DEFAULT now(),
    created_by uuid REFERENCES users(id),
    updated_at timestamptz NOT NULL DEFAULT now(),
    updated_by uuid REFERENCES users(id),
    version integer NOT NULL DEFAULT 1,
    CONSTRAINT ck_facebook_customers_converted
        CHECK ((status = 'converted') = (customer_id IS NOT NULL))
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_facebook_customers_phone
    ON facebook_customers (btrim(phone));
CREATE UNIQUE INDEX IF NOT EXISTS ux_facebook_customers_customer
    ON facebook_customers (customer_id) WHERE customer_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_facebook_customers_branch_status
    ON facebook_customers (branch_id, status, registered_at);

CREATE TABLE IF NOT EXISTS facebook_customer_history (
    id uuid PRIMARY KEY,
    facebook_customer_id uuid NOT NULL
        REFERENCES facebook_customers(id) ON DELETE CASCADE,
    field_name varchar(30) NOT NULL,
    old_value text,
    new_value text,
    created_at timestamptz NOT NULL DEFAULT now(),
    created_by uuid REFERENCES users(id)
);
CREATE INDEX IF NOT EXISTS ix_facebook_customer_history_customer
    ON facebook_customer_history (facebook_customer_id, field_name, created_at);
