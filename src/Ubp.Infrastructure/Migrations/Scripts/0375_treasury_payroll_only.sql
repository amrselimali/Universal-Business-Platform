-- 0375: علامة «للمرتبات فقط» على الخزينة — تُستبعد من قوائم نقطة البيع
-- ومصروفات التشغيل والسندات وتبقى في صرف دورات المرتبات.
-- الافتراضي مطفأ فلا يتغير ظهور أي خزينة قائمة.
ALTER TABLE treasuries
    ADD COLUMN IF NOT EXISTS payroll_only boolean NOT NULL DEFAULT false;
