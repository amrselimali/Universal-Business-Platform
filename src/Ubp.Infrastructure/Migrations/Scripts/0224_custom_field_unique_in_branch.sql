-- 0224 — خيار «لا يتكرر داخل الفرع» لكل حقل مخصص للعملاء.
-- كان منع تكرار الكود الورقي يعتمد على وجود كلمة paper في مفتاح الحقل، فلم يعمل مع مفاتيح
-- مثل manual_code. الآن يُعلَّم الحقل صراحة، وتُعلَّم الحقول الحالية التي تُعرض كـ«كود ورقي»
-- (المفتاح فيه paper/waraq أو التسمية فيها «ورق» أو paper) بنفس قاعدة PartnerCustomFieldRules.
ALTER TABLE custom_field_definitions
    ADD COLUMN IF NOT EXISTS is_unique_in_branch boolean NOT NULL DEFAULT false;

UPDATE custom_field_definitions
SET is_unique_in_branch = true
WHERE entity_name = 'customers'
  AND is_unique_in_branch = false
  AND (field_key ILIKE '%paper%' OR field_key ILIKE '%waraq%'
       OR label_ar LIKE '%ورق%' OR label_en ILIKE '%paper%');

