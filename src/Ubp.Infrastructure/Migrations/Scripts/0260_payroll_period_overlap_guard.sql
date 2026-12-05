-- 0260 — حارس تكرار فترة المرتبات: لا دورتان *مرحّلتان* لفترة متداخلة لنفس الفرع/المجموعة
-- ---------------------------------------------------------------------------
-- المشكلة (تقرير دورة المرتبات 2026-12-05 — الحرجة 2): لم يكن هناك أي حارس يمنع
-- حساب وصرف مرتب الشهر نفسه مرتين لدورتين عاديتين متداخلتين في الفترة على الفرع
-- نفسه، فيُدفع راتب الموظف مرتين ويُرحَّل مصروف مضاعف. الفحص الخدمي يمنع الإنشاء
-- (PayrollRunService.CreateAsync)، وهذا الفهرس يحمي المسار من أي كاتب آخر ومن
-- أي إصدار مستقبلي يتجاوز الخدمة.
--
-- القيود المقصودة:
--   * الدورات العادية فقط (run_type = 'REGULAR') — دورات التسوية (ADJUSTMENT)
--     بطبيعتها تغطي نفس الفترة فلا تدخل الحارس.
--   * الحالات المرحّلة/المدفوعة/المغلقة فقط — المسودات والملغاة لا تتعارض،
--     فتبقى مرونة الإنشاء وإعادة المحاولة كما هي، وتُحرَّر الفترة عند الإلغاء.
--   * مجموعة محددة تتعارض مع مجموعتها أو مع دورة بلا مجموعة (تغطي الكل)،
--     ومجموعتان مختلفتان لا تتعارضان (تشغيل كل مجموعة على حدة مشروع).
--
-- كل فهرس يُنشأ فقط إذا لم توجد صفوف متعارضة قائمة: قاعدة إنتاج فيها تكرار
-- تاريخي لا تُكسر ترحيلها، ويبقى الحارس الخدمي + فحص وقت الترحيل هو الغطاء لها.
-- (لا حذف ولا تعديل لصف قائم.)

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM payroll_runs
        WHERE run_type = 'REGULAR'
          AND status IN ('posted', 'partially_paid', 'paid', 'closed')
          AND branch_id IS NOT NULL
          AND group_id IS NULL
        GROUP BY branch_id, salary_from, salary_to
        HAVING count(*) > 1
    ) THEN
        CREATE UNIQUE INDEX IF NOT EXISTS ux_payroll_runs_period_no_group
            ON payroll_runs (branch_id, salary_from, salary_to)
            WHERE run_type = 'REGULAR'
              AND status IN ('posted', 'partially_paid', 'paid', 'closed')
              AND branch_id IS NOT NULL
              AND group_id IS NULL;
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM payroll_runs
        WHERE run_type = 'REGULAR'
          AND status IN ('posted', 'partially_paid', 'paid', 'closed')
          AND branch_id IS NOT NULL
          AND group_id IS NOT NULL
        GROUP BY branch_id, group_id, salary_from, salary_to
        HAVING count(*) > 1
    ) THEN
        CREATE UNIQUE INDEX IF NOT EXISTS ux_payroll_runs_period_with_group
            ON payroll_runs (branch_id, group_id, salary_from, salary_to)
            WHERE run_type = 'REGULAR'
              AND status IN ('posted', 'partially_paid', 'paid', 'closed')
              AND branch_id IS NOT NULL
              AND group_id IS NOT NULL;
    END IF;
END $$;

-- فهرس مساعد لفحص التداخل الخدمي (فرع + فترة) على كل الحالات.
CREATE INDEX IF NOT EXISTS ix_payroll_runs_branch_period
    ON payroll_runs (branch_id, salary_from, salary_to)
    WHERE branch_id IS NOT NULL;
