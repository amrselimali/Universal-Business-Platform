using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// التعديل المباشر للأرصدة الافتتاحية للعميل: قراءة البنود القابلة للتعديل وتحديثها
/// (أو إضافة/حذف بند) في معاملة واحدة، مع إعادة حساب reserved_qty وإجمالي الحجز
/// والمسدد. لا تُنشأ قيود ولا سندات ولا حركة مخزون — تمامًا مثل إنشاء الرصيد.
/// </summary>
public sealed partial class PartnerRepository
{
    private sealed class OpeningBalanceRow
    {
        public Guid BookingId { get; set; }
        public Guid BookingLineId { get; set; }
        public Guid BranchId { get; set; }
        public string? DocNo { get; set; }
        public DateTime BookingDate { get; set; }
        public string Status { get; set; } = "";
        public Guid ServiceId { get; set; }
        public string ServiceCode { get; set; } = "";
        public string ServiceName { get; set; } = "";
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal PaidAmount { get; set; }
        public decimal ExecutedDueAmount { get; set; }
        /// <summary>إجمالي الحجز كاملًا (كل بنوده) — أساس حد المسدد في الحجز متعدد البنود.</summary>
        public decimal BookingTotal { get; set; }
        public decimal DeliveredQty { get; set; }
        public decimal InvoicedQty { get; set; }
        public decimal TransferredQty { get; set; }
        public decimal SettledQty { get; set; }
        public int PaymentCount { get; set; }
        public int SettlementCount { get; set; }
        public int RelatedCount { get; set; }
        public int LineCount { get; set; }
        /// <summary>تنفيذات تمنع حذف الحجز: أي تنفيذ غير ملغي آمن وحده.</summary>
        public int BlockingExecutionCount { get; set; }
        public decimal ReceiptsAmount { get; set; }
    }

    private sealed class OpeningEditServiceRow
    {
        public Guid Id { get; set; }
        public Guid BaseUnitId { get; set; }
        public string ItemType { get; set; } = "";
        public bool IsActive { get; set; }
        public Guid? BranchId { get; set; }
    }

    private const string OpeningBalanceSelect = """
        SELECT b.id AS BookingId, l.id AS BookingLineId, b.branch_id AS BranchId,
               b.doc_no AS DocNo, b.booking_date AS BookingDate, b.status AS Status,
               l.item_id AS ServiceId, i.code AS ServiceCode, i.name_ar AS ServiceName,
               l.quantity AS Quantity, l.unit_price AS UnitPrice,
               b.deposit_amount AS PaidAmount,
               b.opening_executed_due_amount AS ExecutedDueAmount,
               b.total_amount AS BookingTotal,
               l.delivered_qty AS DeliveredQty, l.invoiced_qty AS InvoicedQty,
               l.transferred_qty AS TransferredQty, l.settled_qty AS SettledQty,
               (SELECT count(*)::int FROM booking_payments p WHERE p.booking_id = b.id)
                   AS PaymentCount,
               COALESCE((SELECT SUM(p.amount) FROM booking_payments p
                          WHERE p.booking_id = b.id), 0) AS ReceiptsAmount,
               (SELECT count(*)::int FROM customer_account_settlement_lines s
                 WHERE s.booking_id = b.id) AS SettlementCount,
               (SELECT count(*)::int FROM bookings x WHERE x.related_booking_id = b.id)
                   AS RelatedCount,
               (SELECT count(*)::int FROM booking_lines bl WHERE bl.booking_id = b.id)
                   AS LineCount,
               (SELECT count(*)::int FROM booking_executions e
                 WHERE e.booking_id = b.id
                   AND NOT (e.status = 'cancelled'
                            AND e.journal_entry_id IS NULL
                            AND e.stock_document_id IS NULL
                            AND NOT EXISTS (SELECT 1 FROM booking_session_supplements sup
                                             WHERE sup.original_execution_id = e.id
                                                OR sup.execution_id = e.id)
                            AND NOT EXISTS (SELECT 1 FROM payroll_commission_entries ce
                                             JOIN booking_execution_lines el
                                               ON el.id = ce.execution_line_id
                                             WHERE el.execution_id = e.id)))
                   AS BlockingExecutionCount
        FROM bookings b
        JOIN booking_lines l ON l.booking_id = b.id
        JOIN items i ON i.id = l.item_id
        WHERE b.customer_id = @customerId AND b.is_opening_balance
        """;

    /// <summary>
    /// سبب منع التعديل قبل أي عملية على البند: التنفيذ/التحصيل/التحويل/التسوية
    /// أو ارتباط بحجز آخر. البند الحر فقط هو القابل للتعديل والحذف.
    /// </summary>
    private static string? OpeningBalanceLockReason(OpeningBalanceRow row)
    {
        if (row.LineCount > 1) return "opening_balances.lock_multiline";
        if (Math.Max(row.DeliveredQty, row.InvoicedQty) > 0)
            return "opening_balances.lock_executed";
        if (row.BlockingExecutionCount > 0)
            return "opening_balances.lock_execution";
        if (row.SettledQty > 0 || row.SettlementCount > 0)
            return "opening_balances.lock_settled";
        if (row.TransferredQty != 0) return "opening_balances.lock_transferred";
        if (row.PaymentCount > 0) return "opening_balances.lock_collected";
        if (row.Status is not ("confirmed" or "partially_delivered" or "completed"))
            return "opening_balances.lock_status";
        if (row.RelatedCount > 0) return "opening_balances.lock_linked";
        return null;
    }

    /// <summary>
    /// المسدد قابل للتعديل في كل الأحوال — حتى بعد التنفيذ أو التحصيل أو التحويل أو التسوية
    /// وفي الحجز متعدد البنود — بنفس منطق الرصيد الافتتاحي: يحدّث deposit_amount فقط بلا أي
    /// أثر محاسبي، ويُستثنى فقط الحجز الملغى/المعكوس/المنتهي.
    /// </summary>
    private static bool OpeningBalancePaidEditable(OpeningBalanceRow row) =>
        row.Status is not ("cancelled" or "reversed" or "expired");

    /// <summary>
    /// أقصى مسدد = إجمالي الحجز ناقص الإيصالات المسجلة، محسوبًا من **القيم الأصلية
    /// بكامل علاماتها العشرية** (بدون تقريب) — ويُقبل المسدد مع تسامح 3 علامات عشرية.
    /// </summary>
    private static decimal OpeningBalanceMaxPaid(OpeningBalanceRow row) =>
        (row.BookingTotal > 0 ? row.BookingTotal : row.Quantity * row.UnitPrice)
        - row.ReceiptsAmount;

    /// <summary>الكمية المستهلكة من البند: محولة ومنفذة ومسوّاة — حد أدنى لكمية التعديل.</summary>
    private static decimal OpeningBalanceConsumedQty(OpeningBalanceRow row) =>
        Math.Max(row.TransferredQty, 0) + row.DeliveredQty + row.SettledQty;

    /// <summary>
    /// فك قفل الكمية والسعر بعد تحويل جزئي فقط: بند وحيد بحالة صالحة وباقٍ غير مستهلك.
    /// التحويل الكلي يبقى مقفولًا، والخدمة والحذف مقفولان ما دام فيه محول.
    /// </summary>
    private static bool OpeningBalanceQuantityPriceEditable(OpeningBalanceRow row) =>
        row.LineCount == 1 && row.TransferredQty > 0 &&
        row.Status is "confirmed" or "partially_delivered" or "completed" &&
        row.Quantity > OpeningBalanceConsumedQty(row);

    private static PartnerOpeningBalanceLine MapOpeningBalance(OpeningBalanceRow row) => new()
    {
        BookingId = row.BookingId, BookingLineId = row.BookingLineId, BranchId = row.BranchId,
        DocNo = row.DocNo, BookingDate = row.BookingDate, Status = row.Status,
        ServiceId = row.ServiceId, ServiceCode = row.ServiceCode, ServiceName = row.ServiceName,
        Quantity = row.Quantity, UnitPrice = row.UnitPrice, PaidAmount = row.PaidAmount,
        ExecutedDueAmount = row.ExecutedDueAmount,
        BookingTotal = row.BookingTotal,
        DeliveredQty = row.DeliveredQty, InvoicedQty = row.InvoicedQty,
        TransferredQty = row.TransferredQty, SettledQty = row.SettledQty,
        PaymentCount = row.PaymentCount, SettlementCount = row.SettlementCount,
        RelatedCount = row.RelatedCount, LineCount = row.LineCount,
        ReceiptsAmount = row.ReceiptsAmount,
        LockReasonKey = OpeningBalanceLockReason(row),
        CanEditPaid = OpeningBalancePaidEditable(row),
        CanEditQuantityPrice = OpeningBalanceQuantityPriceEditable(row),
        MinQuantity = OpeningBalanceConsumedQty(row)
    };

    public async Task<IReadOnlyList<PartnerOpeningBalanceLine>> ListOpeningBalancesAsync(
        Guid customerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<OpeningBalanceRow>(new CommandDefinition(
            OpeningBalanceSelect +
            " ORDER BY b.booking_date, b.doc_no NULLS LAST, l.line_no",
            new { customerId }, cancellationToken: ct));
        return rows.Select(MapOpeningBalance).ToList();
    }

    private static decimal RoundAmount(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);

}
