namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// مصدر واحد لتعريف «تحصيلات الشفتات» — قرار صاحب المشروع 2026-12-26:
/// «الإيراد النقدي» بنفس منطق «تحصيلات الشفتات» حرفيًا لنفس الفرع والفترة.
/// التعريف: مجموع ReceiptsTotal للشفتات المفتوحة داخل الفترة بأي حالة
/// (أحدث 300 كما تعرضها قائمة الشفتات)، ولكل شفت: إيصالات قبض الفرع غير
/// الملغاة المنشأة داخل نافذة الشفت بغض النظر عن ربطها به، أو المرتبطة به
/// ونوعها REVERSAL/ADJUSTED، وسند تسوية العميلة بالسالب، + جلسات الموظفين
/// المرتبطة بالشفت. بلا تحميلات ولا تسويات عملاء/دكتور إضافية.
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
                    AND ((v.created_at >= {shiftAlias}.opened_at
                          AND ({shiftAlias}.closed_at IS NULL
                               OR v.created_at <= {shiftAlias}.closed_at))
                         OR (v.shift_id = {shiftAlias}.id
                             AND v.receipt_type IN ('REVERSAL', 'ADJUSTED')))), 0)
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
