-- 0350 — مصدر لقطة رصيد العملاء عند تعديل مراجعة الشفت
-- تعديل إيصال أثناء مراجعة شفت مغلق معلّقة يجدّد لقطة رصيد العملاء
-- بجيل جديد مصدره review_edit (والجيل السابق يبقى محفوظاً)،
-- فتتسع قائمة المصادر المسموحة. الشفت المعتمد نهائياً لا يُمسّ.

ALTER TABLE shift_customer_balance_snapshots
    DROP CONSTRAINT IF EXISTS shift_customer_balance_snapshots_source_check;
ALTER TABLE shift_customer_balance_snapshots
    ADD CONSTRAINT shift_customer_balance_snapshots_source_check
    CHECK (source IN ('close', 'legacy_first_open', 'repair',
                      'review_edit'));
