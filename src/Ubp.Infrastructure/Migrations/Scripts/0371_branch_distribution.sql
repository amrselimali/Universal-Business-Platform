-- 0371 — توزيع على الفروع: سلفة/جزاء/مصروف مسجل منصرف من فرع واحد يُوزَّع
-- بمبالغ محددة على فروع أخرى، كل سطر تحميل على حساب من الشجرة أو على مرتب
-- موظف (سلفة قسط واحد)، عبر حساب الوسيط بين الفروع المربوط في إعدادات
-- الربط (inter_branch_clearing). قيود تسوية جديدة مرحّلة فوراً كقيود عامة،
-- بلا حركة خزينة ولا أثر في الشفتات، ولا تعديل على المستند أو القيد الأصلي.
-- الصلاحية مستقلة BRANCH_DISTRIBUTION على شاشتي السلف ومصروفات التشغيل
-- (تعريفها في AppRegistry، لا تُمنح لأي دور تلقائياً).

CREATE TABLE IF NOT EXISTS branch_distributions (
    id                  uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    doc_no              varchar(30),
    source_type         varchar(20) NOT NULL
                        CHECK (source_type IN ('advance', 'penalty', 'expense')),
    -- للجزاء: معرّف سطر قيد التحميل (journal_entry_lines) لا صف الجزاء.
    source_id           uuid NOT NULL,
    source_branch_id    uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    distribution_date   date NOT NULL,
    total_amount        numeric(18,2) NOT NULL CHECK (total_amount > 0),
    clearing_account_id uuid NOT NULL REFERENCES accounts(id) ON DELETE RESTRICT,
    -- قيد تسوية الأصل بفرع الأصل (مدين الوسيط / دائن حساب الأصل).
    source_journal_entry_id uuid REFERENCES journal_entries(id) ON DELETE SET NULL,
    -- تسوية السلفة/الجزاء المنشأة لتخفيض متبقي الأصل (method = account).
    settlement_id       uuid REFERENCES employee_advance_settlements(id) ON DELETE SET NULL,
    notes               varchar(500),
    created_by          uuid REFERENCES users(id) ON DELETE SET NULL,
    created_at          timestamptz NOT NULL DEFAULT now()
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_branch_distributions_no
    ON branch_distributions (source_branch_id, doc_no) WHERE doc_no IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_branch_distributions_source
    ON branch_distributions (source_type, source_id);

CREATE TABLE IF NOT EXISTS branch_distribution_lines (
    id                uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    distribution_id   uuid NOT NULL REFERENCES branch_distributions(id) ON DELETE CASCADE,
    line_no           integer NOT NULL CHECK (line_no > 0),
    branch_id         uuid NOT NULL REFERENCES branches(id) ON DELETE RESTRICT,
    amount            numeric(18,2) NOT NULL CHECK (amount > 0),
    charge_type       varchar(20) NOT NULL CHECK (charge_type IN ('account', 'payroll')),
    account_id        uuid REFERENCES accounts(id) ON DELETE RESTRICT,
    employee_id       uuid REFERENCES employees(id) ON DELETE RESTRICT,
    created_advance_id uuid REFERENCES employee_advances(id) ON DELETE SET NULL,
    journal_entry_id  uuid REFERENCES journal_entries(id) ON DELETE SET NULL,
    CONSTRAINT ux_branch_distribution_lines UNIQUE (distribution_id, line_no),
    CONSTRAINT ck_branch_distribution_line_target CHECK (
        (charge_type = 'account' AND account_id IS NOT NULL AND employee_id IS NULL)
        OR (charge_type = 'payroll' AND employee_id IS NOT NULL AND account_id IS NULL))
);

CREATE INDEX IF NOT EXISTS ix_branch_distribution_lines_branch
    ON branch_distribution_lines (branch_id);

COMMENT ON TABLE branch_distributions IS
    'توزيع مبلغ سلفة/جزاء/مصروف منصرف من فرع واحد على فروع أخرى عبر الوسيط بين الفروع — 0371.';
COMMENT ON TABLE branch_distribution_lines IS
    'سطور التوزيع: فرع ومبلغ ونوع تحميل (حساب من الشجرة أو مرتب موظف بسلفة قسط واحد) — 0371.';

-- نوع مصدر قيود التوزيع في يومية الأستاذ.
ALTER TABLE journal_entries DROP CONSTRAINT IF EXISTS ck_journal_entries_source_type;
ALTER TABLE journal_entries ADD CONSTRAINT ck_journal_entries_source_type
    CHECK (source_type IN ('manual', 'stock_document', 'stocktake', 'opening', 'invoice',
                           'voucher', 'cash_shift', 'delivery', 'execution',
                           'operating_expense', 'cash_handover', 'service_transfer',
                           'service_transfer_correction', 'service_transfer_reversal',
                           'employee_advance', 'review_adjustment', 'clearing_settlement',
                           'employee_advance_settlement', 'meter_adjustment',
                           'employee_penalty', 'treasury_shortage',
                           'booking_price_adjustment', 'payroll', 'payroll_payment',
                           'employee_session', 'booking_charge', 'purchase_return',
                           'employee_expense', 'branch_distribution'));
