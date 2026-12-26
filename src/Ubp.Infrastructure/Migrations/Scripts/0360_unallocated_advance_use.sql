-- 0360 — استخدام «دفعة مقدمة غير مخصصة» كطريقة سداد
-- حركة التخصيص سالبة ومرتبطة بحركة الإيداع المصدر وسندها وهدفها
-- (حجز أو فاتورة خدمة منفذة)، فينقص رصيد العميل في الفرع وحده
-- ولا يُستخدم المبلغ مرتين.

ALTER TABLE customer_unallocated_advance_movements
    ADD COLUMN IF NOT EXISTS target_document_id uuid
        REFERENCES commercial_documents(id);

CREATE INDEX IF NOT EXISTS ix_unallocated_advance_source_movement
    ON customer_unallocated_advance_movements (source_movement_id, status)
    WHERE source_movement_id IS NOT NULL;
