-- 0339 — تعريف أزرار شاشة مصروفات تشغيلية الحالية في الإعدادات:
-- إظهار الزر واسم مخصص له، ولكل خلية تعليم إظهار وقيمة افتراضية
-- واسم عرض. بلا صفوف محفوظة يبقى كل شيء كما هو الآن.

CREATE TABLE IF NOT EXISTS builtin_expense_button_definitions (
    button_key varchar(40) PRIMARY KEY,
    show_in_screen boolean NOT NULL DEFAULT TRUE,
    custom_name varchar(100),
    updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS builtin_expense_button_cells (
    button_key varchar(40) NOT NULL,
    cell_key varchar(40) NOT NULL,
    show_cell boolean NOT NULL DEFAULT TRUE,
    default_value text,
    label varchar(100),
    PRIMARY KEY (button_key, cell_key)
);
