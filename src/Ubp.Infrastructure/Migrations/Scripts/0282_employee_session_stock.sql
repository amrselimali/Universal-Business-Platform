-- 0282 — جلسات الموظفين تشمل المنتجات مع خصم المخزون:
--   * warehouse_id = مخزن نقطة البيع المختار وقت تسجيل جلسة المنتج (الخدمات بلا مخزن).
--   * الخصم الفعلي (مستند ISSUE + قيد تكلفة) يتم عند اعتماد مراجعة الشفت،
--     بنفس توقيت ترحيل قيد الجلسة وتنفيذات الحجوزات المسودة.
--   * stock_document_id/stock_cost/stock_posted_at = أثر الخصم للتدقيق ومنع التكرار.

ALTER TABLE employee_sessions
    ADD COLUMN IF NOT EXISTS warehouse_id uuid REFERENCES warehouses(id),
    ADD COLUMN IF NOT EXISTS stock_document_id uuid
        REFERENCES stock_documents(id) ON DELETE SET NULL,
    ADD COLUMN IF NOT EXISTS stock_cost numeric(18,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS stock_posted_at timestamptz,
    ADD COLUMN IF NOT EXISTS stock_posted_by uuid REFERENCES users(id);

CREATE INDEX IF NOT EXISTS ix_employee_sessions_warehouse
    ON employee_sessions (warehouse_id) WHERE warehouse_id IS NOT NULL;

COMMENT ON COLUMN employee_sessions.warehouse_id IS
    'مخزن خصم المنتج في جلسة الموظف (مخزن نقطة البيع المختار) — 0282';
COMMENT ON COLUMN employee_sessions.stock_posted_at IS
    'وقت خصم مخزون المنتج عند اعتماد مراجعة الشفت — 0282';
