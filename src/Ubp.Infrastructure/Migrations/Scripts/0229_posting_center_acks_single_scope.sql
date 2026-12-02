-- 0229 — اعتماد فرق واحد لكل بُعد (حساب/مطابقة/خزينة) وفرع، بدل ربطه بالفترة
-- السبب: تغيير فلتر الفترة كان يُنشئ مفتاحًا جديدًا فيرجع الفرق رغم اعتماده.
-- يُحتفظ بآخر فترة/مبلغ/ملاحظة للعِلم، والمقارنة تصير على المبلغ الحالي.
DELETE FROM posting_center_difference_acks a
USING posting_center_difference_acks b
WHERE a.scope_kind = b.scope_kind
  AND a.scope_key = b.scope_key
  AND a.branch_id = b.branch_id
  AND a.id <> b.id
  AND a.acknowledged_at < b.acknowledged_at;

ALTER TABLE posting_center_difference_acks DROP CONSTRAINT IF EXISTS ux_pca_scope;

CREATE UNIQUE INDEX IF NOT EXISTS ux_pca_scope_single
    ON posting_center_difference_acks (scope_kind, scope_key, branch_id);
