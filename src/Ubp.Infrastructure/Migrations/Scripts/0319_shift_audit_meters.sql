-- 0319 — علامة Audit لجزء رصيد عدادات الأجهزة في تقرير الشفت.
-- نفس آلية 0317: هوية صف ثابتة (قسم + مفتاح مصدر الصف)، حفظ فوري وإلغاء
-- قبل اعتماد مراجعة الشفت، ثم قفل بعد الاعتماد مع بقاء الحالة ظاهرة.
ALTER TABLE shift_audit_marks
    DROP CONSTRAINT IF EXISTS shift_audit_marks_section_check;
ALTER TABLE shift_audit_marks
    ADD CONSTRAINT shift_audit_marks_section_check
    CHECK (section IN ('collections', 'expenses', 'cash_counts', 'meters'));
