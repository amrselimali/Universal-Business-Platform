-- 0286 — المرحلة 1 (الحضور): قواعد حضور قابلة للضبط بالكامل من الشاشات.
-- كل القيم الجديدة افتراضياً تحفظ السلوك القائم تماماً (معطّلة/بلا قيمة)،
-- ولا يتغير أي حساب حتى يفعّل المستخدم الإعداد من شاشته:
--   attendance_shifts (سياسة الحضور في شاشة «إعدادات الحضور»):
--     day_deduction_basis/divisor   أساس خصم اليوم: أيام الفترة الفعلية أو مقسوم ثابت
--     incomplete_punch_enabled      استكمال البصمة الناقصة بساعات الموظف القياسية
--     incomplete_threshold_time     حد وقت اعتبار البصمة الواحدة دخولاً/خروجاً
--     apply_rules_in_cycle          تطبيق قواعد الحضور داخل دورة المرتبات تلقائياً
--     lateness_by_arrival_enabled   التأخير بوقت الوصول مقابل الحضور المعياري للفرع
--     overtime_tier2_threshold_hours/multiplier  شريحة إضافي ثانية بحدّ ومعامل
--     rest_day_allowance            عدّاد أيام راحة لا تُحسب غياباً في الفترة
--     no_attendance_alert_mode      off|warning|blocking لنشط بلا حضور طوال الفترة
--     paid_leave_clears_absence     إجازة مدفوعة معتمدة تمسح غياب صف اليومية
--   payroll_employee_profiles (ملف الموظف):
--     hourly_rate                   سعر ساعة صريح (NULL = الاشتقاق القائم)
--     lateness_grace_minutes        سماح تأخير خاص بالموظف (NULL = سماح الوردية)
--   branch_attendance_standards: الحضور المعياري الاختياري لكل فرع.
--   payroll_period_defaults: افتراضي فترة المرتب (يوم بداية/نهاية) عند إنشاء دورة.

ALTER TABLE attendance_shifts
    ADD COLUMN IF NOT EXISTS day_deduction_basis varchar(20) NOT NULL DEFAULT 'period_days',
    ADD COLUMN IF NOT EXISTS day_deduction_divisor numeric(6,2),
    ADD COLUMN IF NOT EXISTS incomplete_punch_enabled boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS incomplete_threshold_time time,
    ADD COLUMN IF NOT EXISTS apply_rules_in_cycle boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS lateness_by_arrival_enabled boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS overtime_tier2_threshold_hours numeric(6,2),
    ADD COLUMN IF NOT EXISTS overtime_tier2_multiplier numeric(5,2),
    ADD COLUMN IF NOT EXISTS rest_day_allowance integer NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS no_attendance_alert_mode varchar(20) NOT NULL DEFAULT 'off',
    ADD COLUMN IF NOT EXISTS paid_leave_clears_absence boolean NOT NULL DEFAULT false;

ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_day_deduction_basis;
ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_day_deduction_divisor;
ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_overtime_tier2;
ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_rest_day_allowance;
ALTER TABLE attendance_shifts DROP CONSTRAINT IF EXISTS ck_attendance_shift_no_attendance_alert;

ALTER TABLE attendance_shifts
    ADD CONSTRAINT ck_attendance_shift_day_deduction_basis
        CHECK (day_deduction_basis IN ('period_days', 'fixed_divisor')),
    ADD CONSTRAINT ck_attendance_shift_day_deduction_divisor
        CHECK (day_deduction_divisor IS NULL OR day_deduction_divisor > 0),
    ADD CONSTRAINT ck_attendance_shift_overtime_tier2
        CHECK ((overtime_tier2_threshold_hours IS NULL OR overtime_tier2_threshold_hours >= 0)
           AND (overtime_tier2_multiplier IS NULL
                OR (overtime_tier2_multiplier >= 0 AND overtime_tier2_multiplier <= 10))),
    ADD CONSTRAINT ck_attendance_shift_rest_day_allowance
        CHECK (rest_day_allowance >= 0),
    ADD CONSTRAINT ck_attendance_shift_no_attendance_alert
        CHECK (no_attendance_alert_mode IN ('off', 'warning', 'blocking'));

COMMENT ON COLUMN attendance_shifts.day_deduction_basis IS
    'أساس خصم اليوم: period_days (أيام الفترة الفعلية) أو fixed_divisor (مقسوم ثابت) — 0286.';
COMMENT ON COLUMN attendance_shifts.day_deduction_divisor IS
    'المقسوم الثابت لخصم اليوم عند اختيار fixed_divisor (مثال 30) — 0286.';
COMMENT ON COLUMN attendance_shifts.incomplete_punch_enabled IS
    'استكمال البصمة الناقصة بساعات الموظف القياسية بعد اعتماد الحالة من الشاشة — 0286.';
COMMENT ON COLUMN attendance_shifts.incomplete_threshold_time IS
    'حد وقت اعتبار البصمة الواحدة دخولاً (قبله) أو خروجاً (عنده/بعده)؛ NULL = نمط الموظف/الوردية — 0286.';
COMMENT ON COLUMN attendance_shifts.apply_rules_in_cycle IS
    'تطبيق قواعد الحضور داخل دورة المرتبات على فترة المتغيرات كلها قبل الحساب — 0286.';
COMMENT ON COLUMN attendance_shifts.lateness_by_arrival_enabled IS
    'التأخير بوقت الوصول مقابل الحضور المعياري للفرع — 0286.';
COMMENT ON COLUMN attendance_shifts.overtime_tier2_threshold_hours IS
    'حد ساعات الإضافي الذي تبدأ بعده الشريحة الثانية؛ NULL = بلا شريحة ثانية — 0286.';
COMMENT ON COLUMN attendance_shifts.overtime_tier2_multiplier IS
    'معامل الشريحة الثانية للإضافي — 0286.';
COMMENT ON COLUMN attendance_shifts.rest_day_allowance IS
    'عدّاد أيام الراحة في الفترة التي لا تُحسب غياباً (0 = معطّل) — 0286.';
COMMENT ON COLUMN attendance_shifts.no_attendance_alert_mode IS
    'نشط بلا حضور طوال الفترة: off أو warning (تنبيه) أو blocking (ملاحظة مانعة) بدل خصم الشهر كاملاً — 0286.';
COMMENT ON COLUMN attendance_shifts.paid_leave_clears_absence IS
    'إجازة مدفوعة معتمدة تمسح ساعات غياب صف اليومية في يومها — 0286.';

ALTER TABLE payroll_employee_profiles
    ADD COLUMN IF NOT EXISTS hourly_rate numeric(12,4),
    ADD COLUMN IF NOT EXISTS lateness_grace_minutes integer;

ALTER TABLE payroll_employee_profiles DROP CONSTRAINT IF EXISTS ck_payroll_profile_hourly_rate;
ALTER TABLE payroll_employee_profiles DROP CONSTRAINT IF EXISTS ck_payroll_profile_lateness_grace;
ALTER TABLE payroll_employee_profiles
    ADD CONSTRAINT ck_payroll_profile_hourly_rate
        CHECK (hourly_rate IS NULL OR hourly_rate > 0),
    ADD CONSTRAINT ck_payroll_profile_lateness_grace
        CHECK (lateness_grace_minutes IS NULL OR lateness_grace_minutes >= 0);

COMMENT ON COLUMN payroll_employee_profiles.hourly_rate IS
    'سعر ساعة صريح للموظف يُستخدم في تسعير الغياب/الإضافي؛ NULL = الاشتقاق القائم من الراتب — 0286.';
COMMENT ON COLUMN payroll_employee_profiles.lateness_grace_minutes IS
    'سماح تأخير خاص بالموظف بالدقائق؛ NULL = سماح الوردية — 0286.';

CREATE TABLE IF NOT EXISTS branch_attendance_standards (
    branch_id uuid PRIMARY KEY REFERENCES branches(id),
    standard_arrival_time time,
    is_active boolean NOT NULL DEFAULT true,
    updated_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE branch_attendance_standards IS
    'الحضور المعياري الاختياري لكل فرع (وقت الوصول المعياري) لحساب التأخير بوقت الوصول — 0286.';

CREATE TABLE IF NOT EXISTS payroll_period_defaults (
    id integer PRIMARY KEY CHECK (id = 1),
    is_enabled boolean NOT NULL DEFAULT false,
    start_day integer NOT NULL DEFAULT 1 CHECK (start_day BETWEEN 1 AND 31),
    end_day integer NOT NULL DEFAULT 31 CHECK (end_day BETWEEN 1 AND 31),
    updated_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE payroll_period_defaults IS
    'افتراضي فترة المرتب عند إنشاء دورة: يوم بداية/نهاية (مثال 24-23)؛ معطّل افتراضياً — 0286.';
INSERT INTO payroll_period_defaults (id) VALUES (1) ON CONFLICT (id) DO NOTHING;

-- وقت البصمة المحلي كما أرسلته الماكينة (الطابع يُخزَّن UTC فيضيع وقت اليوم
-- المحلي) — يلزم لكشف البصمة الناقصة واتجاهها ووقت الوصول. يُعبَّأ رجعياً
-- من حمولة الحدث المحفوظة (event_time بإزاحته) حيث أمكن.
ALTER TABLE attendance_ingest_log
    ADD COLUMN IF NOT EXISTS event_local_time time;
UPDATE attendance_ingest_log
   SET event_local_time = substring(payload::jsonb ->> 'event_time' FROM 12 FOR 5)::time
 WHERE event_local_time IS NULL
   AND payload IS NOT NULL
   AND payload::jsonb ->> 'event_time' ~ '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}';
COMMENT ON COLUMN attendance_ingest_log.event_local_time IS
    'وقت البصمة المحلي كما أرسلته الماكينة بإزاحتها — 0286.';
