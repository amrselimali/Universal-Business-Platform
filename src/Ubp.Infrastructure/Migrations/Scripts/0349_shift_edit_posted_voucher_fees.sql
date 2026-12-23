-- 0349 — تعديل بيانات الشفت لسند مرحّل مع إعادة احتساب عمولة التحصيل
-- حارس السند المرحّل يمنع أي تعديل، فكان تعديل مبلغ سند مرحّل من «تعديل
-- بيانات الشفت» يفشل رغم أن المسار مصمم بقيد فرق. الاستثناء الوحيد:
-- معاملة تعديل بيانات الشفت نفسها تعلّم جلستها بـ app.shift_edit = 'on'
-- (SET LOCAL داخل المعاملة فقط)، فيُسمح بتحديث السند وسطوره داخلها،
-- ويبقى الحذف ممنوعًا للمرحّل ويبقى المنع كاملًا خارجها.

CREATE OR REPLACE FUNCTION fn_voucher_guard()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF OLD.status <> 'draft' THEN
            RAISE EXCEPTION 'POSTED_VOUCHER_IMMUTABLE' USING ERRCODE = '23514';
        END IF;
        RETURN OLD;
    END IF;
    IF OLD.status <> 'draft' THEN
        IF current_setting('app.shift_edit', true) = 'on' THEN
            RETURN NEW;
        END IF;
        IF OLD.status IN ('posted', 'reversed') AND NOT OLD.is_reversed AND NEW.is_reversed
           AND NEW.status IN ('posted', 'reversed')
           AND NEW.total_amount = OLD.total_amount
           AND NEW.fee_total = OLD.fee_total
           AND NEW.treasury_id = OLD.treasury_id
           AND NEW.party_id IS NOT DISTINCT FROM OLD.party_id
           AND NEW.doc_no IS NOT DISTINCT FROM OLD.doc_no
           AND NEW.doc_date = OLD.doc_date
           AND NEW.voucher_type = OLD.voucher_type
           AND NEW.receipt_type = OLD.receipt_type THEN
            RETURN NEW;
        END IF;
        RAISE EXCEPTION 'POSTED_VOUCHER_IMMUTABLE' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION fn_voucher_line_guard()
RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_status varchar;
BEGIN
    IF TG_OP = 'DELETE' AND NOT EXISTS (SELECT 1 FROM vouchers WHERE id = OLD.voucher_id) THEN
        RETURN OLD;
    END IF;
    SELECT status INTO v_status FROM vouchers
    WHERE id = CASE WHEN TG_OP = 'DELETE' THEN OLD.voucher_id ELSE NEW.voucher_id END;
    IF v_status IS DISTINCT FROM 'draft' THEN
        IF TG_OP = 'UPDATE' AND current_setting('app.shift_edit', true) = 'on' THEN
            RETURN NEW;
        END IF;
        RAISE EXCEPTION 'POSTED_VOUCHER_IMMUTABLE' USING ERRCODE = '23514';
    END IF;
    RETURN CASE WHEN TG_OP = 'DELETE' THEN OLD ELSE NEW END;
END;
$$;
