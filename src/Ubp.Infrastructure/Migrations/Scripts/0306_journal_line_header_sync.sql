-- 0306 — فرع سطر القيد وتاريخه نسخة مفروضة من رأس القيد:
--   * رأس القيد هو المصدر المحاسبي الوحيد لفرع القيد وتاريخه؛ فرع
--     السطر وتاريخه منسوخان منه لتسريع كشوف الأستاذ (0021) لكن لم
--     يكن أي قيد يفرض تساويهما، فاختلف رقم حارس الخزينة (يقرأ الرأس)
--     عن رقم شاشة المطابقة (كانت تقرأ السطر).
--   * البيانات القائمة غير المتسقة تُصحَّح صراحة إلى قيم الرأس دون
--     حذف أي سطر ودون مساس بالمبالغ أو الحسابات، وتُعاد بناء مجمّعات
--     الأرصدة الشهرية وأرصدة الأطراف من السطور المرحّلة إن وُجد
--     اختلاف مرحّل أثّر فيها.
--   * من الآن: أي كتابة سطر تأخذ فرع الرأس وتاريخه، وأي تعديل لفرع
--     رأس مسودة أو تاريخه ينعكس على سطوره في نفس المعاملة.

DO $$
DECLARE
    v_posted_mismatch boolean;
BEGIN
    SELECT EXISTS (
        SELECT 1
        FROM journal_entry_lines l
        JOIN journal_entries e ON e.id = l.entry_id
        WHERE e.status = 'posted'
          AND (l.branch_id IS DISTINCT FROM e.branch_id
               OR l.entry_date IS DISTINCT FROM e.entry_date)
    ) INTO v_posted_mismatch;

    -- سطور القيود المرحّلة محمية من التعديل (0021)؛ تعطيل الحارس
    -- هنا لتصحيح النسخة فقط داخل معاملة الترحيل، ثم إعادته فوراً.
    ALTER TABLE journal_entry_lines DISABLE TRIGGER trg_journal_line_guard;

    UPDATE journal_entry_lines l
       SET branch_id = e.branch_id,
           entry_date = e.entry_date
      FROM journal_entries e
     WHERE e.id = l.entry_id
       AND (l.branch_id IS DISTINCT FROM e.branch_id
            OR l.entry_date IS DISTINCT FROM e.entry_date);

    ALTER TABLE journal_entry_lines ENABLE TRIGGER trg_journal_line_guard;

    IF v_posted_mismatch THEN
        -- المجمّعات الشهرية كُتبت عند الترحيل من قيم السطر؛ تُبنى
        -- من جديد من السطور المرحّلة بعد تصحيحها (نفس المبالغ).
        DELETE FROM gl_balances;
        INSERT INTO gl_balances
            (period_month, account_id, branch_id, cost_center_id, debit, credit)
        SELECT date_trunc('month', l.entry_date)::date, l.account_id,
               l.branch_id, l.cost_center_id, sum(l.debit), sum(l.credit)
          FROM journal_entry_lines l
          JOIN journal_entries e ON e.id = l.entry_id
         WHERE e.status = 'posted'
         GROUP BY 1, 2, 3, 4;

        DELETE FROM party_balances;
        INSERT INTO party_balances
            (period_month, account_id, branch_id, party_type, party_id,
             debit, credit)
        SELECT date_trunc('month', l.entry_date)::date, l.account_id,
               l.branch_id,
               CASE WHEN l.customer_id IS NOT NULL THEN 'C' ELSE 'S' END,
               coalesce(l.customer_id, l.supplier_id),
               sum(l.debit), sum(l.credit)
          FROM journal_entry_lines l
          JOIN journal_entries e ON e.id = l.entry_id
         WHERE e.status = 'posted'
           AND (l.customer_id IS NOT NULL OR l.supplier_id IS NOT NULL)
         GROUP BY 1, 2, 3, 4, 5;
    END IF;
END;
$$;

-- كتابة أي سطر (إدخال أو تعديل) تأخذ فرع رأس القيد وتاريخه مهما
-- مرّره الكود، فلا تعود النسخة للاختلاف من أي مسار توليد.
CREATE OR REPLACE FUNCTION fn_journal_line_sync_header()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    SELECT e.branch_id, e.entry_date
      INTO NEW.branch_id, NEW.entry_date
      FROM journal_entries e
     WHERE e.id = NEW.entry_id;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_journal_line_sync_header ON journal_entry_lines;
CREATE TRIGGER trg_journal_line_sync_header
BEFORE INSERT OR UPDATE ON journal_entry_lines
FOR EACH ROW EXECUTE FUNCTION fn_journal_line_sync_header();

-- تعديل فرع رأس مسودة أو تاريخه ينعكس على سطوره فوراً. الرأس
-- المرحّل لا يتغير فرعه أو تاريخه أصلاً بحارس 0021.
CREATE OR REPLACE FUNCTION fn_journal_entry_sync_lines()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    UPDATE journal_entry_lines
       SET branch_id = NEW.branch_id,
           entry_date = NEW.entry_date
     WHERE entry_id = NEW.id
       AND (branch_id IS DISTINCT FROM NEW.branch_id
            OR entry_date IS DISTINCT FROM NEW.entry_date);
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_journal_entry_sync_lines ON journal_entries;
CREATE TRIGGER trg_journal_entry_sync_lines
AFTER UPDATE OF branch_id, entry_date ON journal_entries
FOR EACH ROW
WHEN (OLD.branch_id IS DISTINCT FROM NEW.branch_id
      OR OLD.entry_date IS DISTINCT FROM NEW.entry_date)
EXECUTE FUNCTION fn_journal_entry_sync_lines();

COMMENT ON COLUMN journal_entry_lines.entry_date IS
    'منسوخ من الرأس ومفروض مساوياً له (0306) لتسريع كشوف الأستاذ بدون ربط';
COMMENT ON COLUMN journal_entry_lines.branch_id IS
    'منسوخ من الرأس ومفروض مساوياً له (0306) لعزل الفروع على مستوى البند';
