-- 0359 — الدفعات المقدمة غير المخصصة في رصيد العميلة
-- بند مستقل في لقطة رصيد عميل تقرير الشفت لفرع الشفت، منفصل عن
-- غير المسدد والرصيد المدفوع على الخدمات، ويُحفظ مع اللقطة عند
-- الإغلاق فلا يتغير بشغل لاحق. اللقطات القديمة بصفر.

ALTER TABLE shift_customer_balance_snapshots
    ADD COLUMN IF NOT EXISTS unallocated_advance_amount numeric(18,2)
        NOT NULL DEFAULT 0;
