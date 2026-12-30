-- 0378: حساب جارٍ لكل فرع مربوط في إعدادات الفرع، لتحميل تحويل رصيد
-- العميلة بين فرعين على الجاري بينهما بدل الخزينة (الزيادة التالية)،
-- وكشف حساب الجاري بين فرعين. فارغ للفروع القائمة حتى يُربط،
-- وحساب واحد لا يخدم فرعين حتى يبين رصيد كل فرع عند غيره وحده.
ALTER TABLE branches
    ADD COLUMN IF NOT EXISTS current_account_id uuid
        REFERENCES accounts(id) ON DELETE RESTRICT;
CREATE UNIQUE INDEX IF NOT EXISTS ux_branches_current_account
    ON branches (current_account_id)
    WHERE current_account_id IS NOT NULL;
COMMENT ON COLUMN branches.current_account_id IS
    'الحساب الجاري لهذا الفرع مع باقي الفروع، يُربط من إعدادات الفرع';
