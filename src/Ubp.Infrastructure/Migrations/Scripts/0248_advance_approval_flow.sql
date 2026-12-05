-- 0248 — سير اعتماد السلف قبل الصرف (البند 8 من خطة باقي دورة المرتبات)
-- ---------------------------------------------------------------------------
-- كل بند بحارس IF EXISTS / IF NOT EXISTS فيعمل على قاعدة جديدة أو مُرقَّعة.
-- (1) توسيع فحص الحالة: ('draft','posted') ← ('draft','approved','posted',
--     'rejected','cancelled') — القيمة 'approved' محجوزة في القائمة لاتساق
--     السير، وإن كان التنفيذ الحالي ينتقل من 'draft' إلى 'posted' مباشرة
--     عند الاعتماد والصرف (حالتي الطلب مدمجتان — القرار 1: draft = طلب
--     بانتظار الاعتماد).
-- (2) approved_by / approved_at: المعتمِد وتاريخ الاعتماد والصرف.
-- (3) rejection_reason: سبب الرفض الإلزامي.
-- (4) requested_installments: عدد الأقساط المطلوب في حوار الطلب (البند 9).
-- (5) post_immediately: مصدر الطلب — من شاشة السلف يُرحَّل القيد فوراً بلا
--     تأجيل على الشفت، ومن المصروفات يؤجل على الشفت المفتوح (نفس تمييز
--     CreateAndPostAsync الحالي عبر EmployeeAdvanceInput.PostImmediately)؛
--     لا بد من حفظه على الصف لأن الصرف يحدث لاحقاً من الاعتماد.
-- والسلف المصروفة قبل النشر تبقى 'posted' كما هي (بلا تغيير).

-- (1) فحص الحالة — القيد بلا اسم في 0084 فيسمّيه Postgres
--     employee_advances_status_check.
ALTER TABLE employee_advances DROP CONSTRAINT IF EXISTS employee_advances_status_check;
ALTER TABLE employee_advances ADD CONSTRAINT employee_advances_status_check
    CHECK (status IN ('draft', 'approved', 'posted', 'rejected', 'cancelled'));

-- (2) المعتمِد وتاريخ الاعتماد
ALTER TABLE employee_advances
    ADD COLUMN IF NOT EXISTS approved_by uuid REFERENCES users(id) ON DELETE SET NULL;
ALTER TABLE employee_advances
    ADD COLUMN IF NOT EXISTS approved_at timestamptz;

-- (3) سبب الرفض
ALTER TABLE employee_advances
    ADD COLUMN IF NOT EXISTS rejection_reason varchar(500);

-- (4) عدد الأقساط المطلوب (البند 9)
ALTER TABLE employee_advances
    ADD COLUMN IF NOT EXISTS requested_installments integer;
ALTER TABLE employee_advances DROP CONSTRAINT IF EXISTS ck_employee_advances_requested_installments;
ALTER TABLE employee_advances ADD CONSTRAINT ck_employee_advances_requested_installments
    CHECK (requested_installments IS NULL
           OR (requested_installments BETWEEN 1 AND 120));

-- (5) الترحيل الفوري عند الصرف (من شاشة السلف) مقابل التأجيل على الشفت
ALTER TABLE employee_advances
    ADD COLUMN IF NOT EXISTS post_immediately boolean NOT NULL DEFAULT false;

-- (6) حساب الصرف من الشجرة (مصدر الصرف البديل عن الخزينة — 0232): لم يكن
--     يُحفظ على الصف لأن القيد كان يُنشأ فوراً؛ وفي سير الاعتماد يجب حفظه
--     من الطلب حتى الصرف بعد الاعتماد.
ALTER TABLE employee_advances
    ADD COLUMN IF NOT EXISTS credit_account_id uuid REFERENCES accounts(id) ON DELETE SET NULL;

CREATE INDEX IF NOT EXISTS ix_employee_advances_status
    ON employee_advances (status);
