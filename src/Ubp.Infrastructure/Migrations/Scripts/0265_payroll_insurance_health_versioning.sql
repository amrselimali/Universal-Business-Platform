-- 0265 — ترقيم سنوي لسياسات التأمينات وقواعد التأمين الصحي
-- ---------------------------------------------------------------------------
-- الخلل: UNIQUE(code) وحده على الجدولين كان يجعل حفظ سنة جديدة بنفس الكود
-- يمحو السنة السابقة (ON CONFLICT (code) DO UPDATE يستبدل الصف كاملاً، ومنها
-- effective_from). بعد هذا الترحيل يصبح المفتاح (code, effective_from) في
-- الجدولين، فيتعايش إصدار كل سنة مع سابقه، ويختار الحساب السياسة/القاعدة
-- السارية في تاريخ الدورة (الاستعلامات تقيد بـ effective_from/effective_to
-- أصلاً وترتب effective_from DESC).
-- (لا DELETE ولا UPDATE لصف قائم — تغييرات مخطط فقط — ولا يفشل التشغيل أبداً:
--  عند وجود تكرارات يُسجَّل تنبيه ويُتخطَّى إنشاء الفهرس الفريد، كما في 0263.)

DO $$
DECLARE
    v_name text;
    v_has_composite boolean;
BEGIN
    -- (أ) payroll_insurance_policies: إسقاط UNIQUE(code) وحده إن وُجد.
    -- القيد أضافه 0126 باسم تلقائي payroll_insurance_policies_code_key، لكن
    -- 0119 أنشأ الجدول قبله بلا هذا القيد، فالاسم يُبحث ديناميكياً لا افتراضاً.
    SELECT conname INTO v_name
      FROM pg_constraint
     WHERE conrelid = 'public.payroll_insurance_policies'::regclass
       AND contype = 'u'
       AND pg_get_constraintdef(oid) = 'UNIQUE (code)';
    IF v_name IS NOT NULL THEN
        EXECUTE format('ALTER TABLE public.payroll_insurance_policies DROP CONSTRAINT %I', v_name);
        RAISE NOTICE '0265: dropped code-only UNIQUE constraint % on payroll_insurance_policies', v_name;
    END IF;

    -- أي فهرس فريد مستقل على (code) وحده (غير قيد) يُسقَط أيضاً.
    FOR v_name IN
        SELECT i.relname
          FROM pg_index ix
          JOIN pg_class i ON i.oid = ix.indexrelid
          JOIN pg_class t ON t.oid = ix.indrelid
          JOIN pg_namespace n ON n.oid = t.relnamespace
         WHERE n.nspname = 'public' AND t.relname = 'payroll_insurance_policies'
           AND ix.indisunique
           AND pg_get_indexdef(ix.indexrelid) LIKE '%(code)'
           AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conindid = ix.indexrelid)
    LOOP
        EXECUTE format('DROP INDEX public.%I', v_name);
        RAISE NOTICE '0265: dropped code-only unique index % on payroll_insurance_policies', v_name;
    END LOOP;

    -- ضمان المفتاح المركب (code, effective_from): موجود أصلاً كقيد من 0119/0126
    -- في القواعد المنشأة عبر الترحيلات، فيُنشأ فهرس فريد بالاسم أدناه فقط إن غاب.
    SELECT EXISTS (
        SELECT 1 FROM pg_constraint
         WHERE conrelid = 'public.payroll_insurance_policies'::regclass
           AND contype = 'u'
           AND pg_get_constraintdef(oid) = 'UNIQUE (code, effective_from)'
    ) OR EXISTS (
        SELECT 1 FROM pg_index ix
          JOIN pg_class t ON t.oid = ix.indrelid
          JOIN pg_namespace n ON n.oid = t.relnamespace
         WHERE n.nspname = 'public' AND t.relname = 'payroll_insurance_policies'
           AND ix.indisunique
           AND pg_get_indexdef(ix.indexrelid) LIKE '%(code, effective_from)'
    ) INTO v_has_composite;

    IF NOT v_has_composite THEN
        IF EXISTS (
            SELECT 1 FROM payroll_insurance_policies
            GROUP BY code, effective_from HAVING count(*) > 1
        ) THEN
            RAISE NOTICE '0265: payroll_insurance_policies has duplicate (code, effective_from) — unique index skipped, clean up duplicates first';
        ELSE
            CREATE UNIQUE INDEX ux_payroll_insurance_policies_code_effective_from
                ON payroll_insurance_policies (code, effective_from);
        END IF;
    END IF;
END $$;

DO $$
DECLARE
    v_name text;
    v_has_composite boolean;
BEGIN
    -- (ب) payroll_health_insurance_rules: إسقاط فهرس 0263 على (code) وحده،
    -- وأي قيد UNIQUE(code) (من 0127 على قواعد أُنشئت قبل 0119)، وأي فهرس
    -- فريد مستقل على (code) وحده — ثم الفهرس المركب (code, effective_from).
    DROP INDEX IF EXISTS public.ux_payroll_health_insurance_rules_code;

    SELECT conname INTO v_name
      FROM pg_constraint
     WHERE conrelid = 'public.payroll_health_insurance_rules'::regclass
       AND contype = 'u'
       AND pg_get_constraintdef(oid) = 'UNIQUE (code)';
    IF v_name IS NOT NULL THEN
        EXECUTE format('ALTER TABLE public.payroll_health_insurance_rules DROP CONSTRAINT %I', v_name);
        RAISE NOTICE '0265: dropped code-only UNIQUE constraint % on payroll_health_insurance_rules', v_name;
    END IF;

    FOR v_name IN
        SELECT i.relname
          FROM pg_index ix
          JOIN pg_class i ON i.oid = ix.indexrelid
          JOIN pg_class t ON t.oid = ix.indrelid
          JOIN pg_namespace n ON n.oid = t.relnamespace
         WHERE n.nspname = 'public' AND t.relname = 'payroll_health_insurance_rules'
           AND ix.indisunique
           AND pg_get_indexdef(ix.indexrelid) LIKE '%(code)'
           AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conindid = ix.indexrelid)
    LOOP
        EXECUTE format('DROP INDEX public.%I', v_name);
        RAISE NOTICE '0265: dropped code-only unique index % on payroll_health_insurance_rules', v_name;
    END LOOP;

    SELECT EXISTS (
        SELECT 1 FROM pg_constraint
         WHERE conrelid = 'public.payroll_health_insurance_rules'::regclass
           AND contype = 'u'
           AND pg_get_constraintdef(oid) = 'UNIQUE (code, effective_from)'
    ) OR EXISTS (
        SELECT 1 FROM pg_index ix
          JOIN pg_class t ON t.oid = ix.indrelid
          JOIN pg_namespace n ON n.oid = t.relnamespace
         WHERE n.nspname = 'public' AND t.relname = 'payroll_health_insurance_rules'
           AND ix.indisunique
           AND pg_get_indexdef(ix.indexrelid) LIKE '%(code, effective_from)'
    ) INTO v_has_composite;

    IF NOT v_has_composite THEN
        IF EXISTS (
            SELECT 1 FROM payroll_health_insurance_rules
            GROUP BY code, effective_from HAVING count(*) > 1
        ) THEN
            RAISE NOTICE '0265: payroll_health_insurance_rules has duplicate (code, effective_from) — unique index skipped, clean up duplicates first';
        ELSE
            CREATE UNIQUE INDEX ux_payroll_health_insurance_rules_code_effective_from
                ON payroll_health_insurance_rules (code, effective_from);
        END IF;
    END IF;
END $$;
