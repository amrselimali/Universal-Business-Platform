namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// مصدر واحد لتعريف «تحصيلات الشفتات» — قرار صاحب المشروع 2026-12-26:
/// «الإيراد النقدي» بنفس منطق «تحصيلات الشفتات» حرفيًا لنفس الفرع والفترة.
/// التعريف: مجموع ReceiptsTotal للشفتات المفتوحة داخل الفترة بأي حالة
/// (أحدث 300 كما تعرضها قائمة الشفتات)، ولكل شفت: إيصالات قبض الفرع غير
/// الملغاة المنشأة داخل فترات فتح الشفت الفعلية (0362: فتح أول وإعادة
/// فتح، فلا تمتد نافذة شفت معاد فتحه فوق الشفتات التالية ولا يتكرر
/// إيصال) بغض النظر عن ربطها به، أو المرتبطة به ونوعها
/// REVERSAL/ADJUSTED، وسند تسوية العميلة بالسالب، + جلسات الموظفين
/// المرتبطة بالشفت. بلا تحميلات ولا تسويات عملاء/دكتور إضافية.
/// شفت بلا فترات مسجلة (بيانات مزروعة مباشرة) يرجع لنافذته القديمة
/// [opened_at, closed_at] كما كانت.
/// كل قارئ للرقم (قائمة الشفتات، مزوّد تحصيل الفرع للمرتبات والإيراد
/// النقدي، شاشة المطابقة، تفصيل رسم الإدارة) يقرأ من هنا فلا يفترق رقمان.
/// </summary>
public static class ShiftCollectionsSql
{
    /// <summary>الشفتات المعروضة في القائمة لفرع وفترة: مفتوحة داخلها، أحدث 300.</summary>
    public static string DisplayedShiftsCte(string fromParam = "@from",
        string toParam = "@to") => $"""
        displayed AS (
            SELECT s.id, s.branch_id, s.code, s.opened_at, s.closed_at
            FROM cashier_shifts s
            WHERE s.branch_id = @branchId
              AND s.opened_at::date BETWEEN {fromParam} AND {toParam}
            ORDER BY s.opened_at DESC, s.id DESC LIMIT 300
        )
        """;

    /// <summary>
    /// شرط وقوع إيصال (باسمه المستعار) داخل فترات فتح شفت فعليًا، أو
    /// مرتبطًا به ونوعه عكسي/معدّل. كل قارئ لسطور التحصيل يستخدمه حتى
    /// يجمع التفصيل للرقم نفسه.
    /// </summary>
    public static string ReceiptInShiftCondition(string shiftAlias,
        string voucherAlias = "v") => $"""
        ((EXISTS (SELECT 1 FROM shift_open_periods p
                  WHERE p.shift_id = {shiftAlias}.id
                    AND {voucherAlias}.created_at >= p.opened_at
                    AND (p.closed_at IS NULL
                         OR {voucherAlias}.created_at <= p.closed_at))
          OR (NOT EXISTS (SELECT 1 FROM shift_open_periods p
                          WHERE p.shift_id = {shiftAlias}.id)
              AND {voucherAlias}.created_at >= {shiftAlias}.opened_at
              AND ({shiftAlias}.closed_at IS NULL
                   OR {voucherAlias}.created_at <= {shiftAlias}.closed_at)))
         OR ({voucherAlias}.shift_id = {shiftAlias}.id
             AND {voucherAlias}.receipt_type IN ('REVERSAL', 'ADJUSTED'))
         -- تحصيل حجز/تنفيذ فائت مربوط بالشفت (0381) ولو أُنشئ بعد إغلاقه.
         OR ({voucherAlias}.shift_id = {shiftAlias}.id
             AND EXISTS (SELECT 1 FROM booking_payments bp
                         JOIN bookings mb ON mb.id = bp.booking_id
                         WHERE bp.voucher_id = {voucherAlias}.id
                           AND (mb.shift_id = {shiftAlias}.id
                                 OR EXISTS (SELECT 1 FROM booking_executions be
                                            WHERE be.booking_id = mb.id
                                              AND be.shift_id = {shiftAlias}.id)))))
        """;

    /// <summary>تحصيلات شفت واحد (ReceiptsTotal) باسمه المستعار في الاستعلام.</summary>
    public static string ReceiptsTotal(string shiftAlias) => $"""
        COALESCE((SELECT SUM(CASE WHEN EXISTS (
                      SELECT 1 FROM customer_account_settlements bs
                      WHERE bs.voucher_id = v.id)
                  THEN -v.total_amount ELSE v.total_amount END)
                  FROM vouchers v
                  WHERE v.branch_id = {shiftAlias}.branch_id
                    AND v.voucher_type = 'receipt'
                    AND v.status <> 'cancelled'
                    AND {ReceiptInShiftCondition(shiftAlias)}), 0)
        + COALESCE((SELECT SUM(es.total_amount) FROM employee_sessions es
                    WHERE es.branch_id = {shiftAlias}.branch_id
                      AND es.shift_id = {shiftAlias}.id
                      AND es.status <> 'cancelled'), 0)
        """;

    /// <summary>
    /// إجمالي تحصيلات الشفتات لفرع وفترة (@branchId وباراميترا الفترة):
    /// هو «تحصيلات الشفتات» في القائمة وهو «الإيراد النقدي» معًا.
    /// </summary>
    public static string PeriodTotalSql(string fromParam = "@from",
        string toParam = "@to") => $"""
        WITH {DisplayedShiftsCte(fromParam, toParam)}
        SELECT COALESCE(SUM({ReceiptsTotal("d")}), 0) FROM displayed d
        """;
}
