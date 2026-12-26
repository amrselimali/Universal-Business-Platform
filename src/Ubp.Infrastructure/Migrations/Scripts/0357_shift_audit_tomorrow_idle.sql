-- 0357 — علامة Audit لجدول مواعيد الموظفين في اليوم التالي وسطرَي حجوزات
-- اليوم التالي وسطر عملاء بلا متابعة أو حجز مستقبلي في تقرير الشفت.
-- نفس آلية 0317: هوية صف ثابتة (قسم + مفتاح مصدر الصف)، حفظ فوري وإلغاء
-- قبل اعتماد مراجعة الشفت، ثم قفل بعد الاعتماد مع بقاء الحالة ظاهرة.
ALTER TABLE shift_audit_marks
    DROP CONSTRAINT IF EXISTS shift_audit_marks_section_check;
ALTER TABLE shift_audit_marks
    ADD CONSTRAINT shift_audit_marks_section_check
    CHECK (section IN ('collections', 'expenses', 'cash_counts', 'meters',
                       'tomorrow_appts', 'tomorrow_bookings', 'idle_customers'));
