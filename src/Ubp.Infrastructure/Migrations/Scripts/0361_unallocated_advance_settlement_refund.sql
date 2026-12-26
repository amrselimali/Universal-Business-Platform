-- 0361 — دفعة مقدمة غير مخصصة في تسوية حساب العميلة
-- تظهر كبند مستقل لفرع التسوية، وتُستخدم في خدمة جديدة من التسوية،
-- أو تُسترد نقديًا بسند صرف مرتبط بشفت مفتوح وحركات الإيداع،
-- بصلاحية استرداد مستقلة UNALLOCATED_ADVANCE_REFUND على شاشة
-- الخدمات المحجوزة لا تُمنح لأي دور افتراضيًا. وسم سند الصرف
-- UNALLOCATED_ADVANCE_REFUND يجعل ترحيله مدين دفعات العملاء
-- المقدمة مقابل الخزينة، لا دفعات موردين.

ALTER TABLE vouchers DROP CONSTRAINT IF EXISTS ck_vouchers_receipt_type;
ALTER TABLE vouchers ADD CONSTRAINT ck_vouchers_receipt_type
    CHECK (receipt_type IN ('ORIGINAL', 'REVERSAL', 'ADJUSTED', 'ADVANCE',
                            'UNALLOCATED_ADVANCE', 'UNALLOCATED_ADVANCE_REFUND'));
