-- 0337 — زر المصروف المخصص الجديد: التاريخ وطريقة السداد غير معلّمتين
-- افتراضياً، فيعمل التاريخ بيوم التسجيل وآجل على المورد/الخزينة
-- بالافتراضي المضبوط في التعريف، دون ظهور في سطر التسجيل إلا لصاحب
-- صلاحية إظهار الخلايا الافتراضية، حتى يعلّمهما صاحب المشروع بنفسه.
-- الأزرار القائمة لا تتغير قيمها؛ إلغاء ظهورهما لزر قائم من تعريفه
-- في الإعدادات ← العامة بإلغاء تعليم خليتي التاريخ والخزينة/طريقة السداد.

ALTER TABLE expense_button_definitions
    ALTER COLUMN show_date SET DEFAULT FALSE,
    ALTER COLUMN show_treasury SET DEFAULT FALSE;

-- «آجل على حساب المورد» خلية مستقلة عن الخزينة: تعليم واسم عرض منفصلان،
-- وقيمتها الافتراضية هي default_on_credit القائمة. الأزرار القائمة تحتفظ
-- بظهورها الحالي: من كانت خليته الخزينة معلّمة يبقى مفتاح آجل ظاهراً له.
ALTER TABLE expense_button_definitions
    ADD COLUMN IF NOT EXISTS show_on_credit boolean NOT NULL DEFAULT FALSE,
    ADD COLUMN IF NOT EXISTS label_on_credit varchar(100);
UPDATE expense_button_definitions SET show_on_credit = show_treasury;
