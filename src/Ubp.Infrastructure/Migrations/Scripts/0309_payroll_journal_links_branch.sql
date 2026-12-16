-- 0309 — قيد استحقاق المرتبات لكل فرع: عمود فرع في رابط القيد وفهرس فريد يشمل الفرع
-- ---------------------------------------------------------------------------------
-- قيد الاستحقاق المجمّع صار واحداً لكل فرع داخل الدورة بدل واحد للدورة كلها،
-- فصار للدورة عدد روابط = عدد فروعها. الفرع يُكتب صريحاً في الرابط ليكون التمييز
-- قطعياً بلا لبس مع الروابط القديمة accrual:{employeeId} (بلا بادئات ولا أنواع مركّبة).
--
-- القيد الواحد يبقى على فرع واحد: 0306 يفرض فرع السطر = فرع الرأس، فلا تتراكم
-- مبالغ فرعين في قيد واحد ولا تتغير تقارير الفروع (ميزان المراجعة/الأستاذ).

ALTER TABLE payroll_journal_links
    ADD COLUMN IF NOT EXISTS branch_id uuid REFERENCES branches(id) ON DELETE RESTRICT;

COMMENT ON COLUMN payroll_journal_links.branch_id IS
    'فرع قيد الاستحقاق المجمّع (0309): صف لكل (دورة، نوع، فرع) — فارغ في روابط ما قبل 0309';

-- تعبئة الفرع في الصفوف القائمة من فرع قيدها المرتبط (قراءة من القيد، بلا مساس به).
UPDATE payroll_journal_links l
   SET branch_id = e.branch_id
  FROM journal_entries e
 WHERE e.id = l.journal_entry_id
   AND l.branch_id IS NULL;

-- الفهرس الفريد القديم (payroll_run_id, posting_type) يُستبدل بفهرس يشمل الفرع،
-- وإلا منع قيد فرع ثانٍ في نفس الدورة.
DO $$
DECLARE
    v_name text;
BEGIN
    SELECT c.conname INTO v_name
      FROM pg_constraint c
     WHERE c.conrelid = 'payroll_journal_links'::regclass
       AND c.contype = 'u'
       AND (
            SELECT array_agg(a.attname::text ORDER BY a.attname::text)
              FROM pg_attribute a
             WHERE a.attrelid = c.conrelid AND a.attnum = ANY(c.conkey)
           ) = ARRAY['payroll_run_id', 'posting_type']::text[];
    IF v_name IS NOT NULL THEN
        EXECUTE format('ALTER TABLE payroll_journal_links DROP CONSTRAINT %I', v_name);
    END IF;
END;
$$;

CREATE UNIQUE INDEX IF NOT EXISTS ux_payroll_journal_links_run_type_branch
    ON payroll_journal_links (payroll_run_id, posting_type, branch_id);

-- الروابط التي بلا فرع (مسارات قديمة) تحتفظ بحماية التكرار القديمة نفسها.
CREATE UNIQUE INDEX IF NOT EXISTS ux_payroll_journal_links_run_type_nobranch
    ON payroll_journal_links (payroll_run_id, posting_type)
    WHERE branch_id IS NULL;

CREATE INDEX IF NOT EXISTS ix_payroll_journal_links_branch
    ON payroll_journal_links (branch_id);
