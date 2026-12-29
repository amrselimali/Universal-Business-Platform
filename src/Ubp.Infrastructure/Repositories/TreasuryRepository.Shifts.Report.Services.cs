using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// حالة سداد الخدمات المحجوزة في تقرير الشفت (0281):
/// * أثناء فتح الشفت تُحسب حيًّا (آخر موقف عند كل تحميل).
/// * عند الإغلاق المبدئي تُحفظ لقطة في <c>shift_service_status</c> ولا يُعاد حسابها بعد ذلك.
/// المعيار على مستوى الحجز كله (نفس شاشة «تحصيلات مستحقة»): إجمالي قيمة
/// المنفذ فعلياً في كل سطور الحجز دون التحويل الوارد/الصادر — 0315 — بسقف
/// إجمالي الحجز، مقابل المدفوع الصافي شاملاً الرصيد المدفوع المنقول وارداً
/// وصادراً + مبلغ التسوية حتى لا تُحسب التسوية مرتين.
/// المستحق للمنفذ = الفرق إن كان موجباً ⇒ «غير مسدد»، وإلا ⇒ «مسدد» لكل
/// سطور الحجز. المستحق يُعرض مرة واحدة على أول سطر مستهلك من الحجز.
/// </summary>
public sealed partial class TreasuryRepository
{
    /// <summary>سطر خدمة محجوزة مع حالة سداده — داخلي للتقرير.</summary>
    private sealed class ShiftServiceLineRow
    {
        public Guid BookingLineId { get; set; }
        public Guid BookingId { get; set; }
        public string? CustomerName { get; set; }
        public string? ItemName { get; set; }
        public string? EmployeeName { get; set; }
        public bool EmployeeIsSenior { get; set; }
        public Guid? EmployeeId { get; set; }
        public DateTime? PurchaseDate { get; set; }
        public decimal Quantity { get; set; }
        public decimal DeliveredQty { get; set; }
        public decimal ConsumedQty { get; set; }
        public decimal RemainingQty { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal RemainingValue { get; set; }
        public decimal DueAmount { get; set; }
        public bool IsPaid { get; set; }
        public string? OperationType { get; set; }
    }

    /// <summary>
    /// خدمة الشفت الحيّة: كل بنود الحجوزات المنسوبة للشفت (أُنشئت فيه، أو نُفِّذت فيه،
    /// أو حُصِّلت فيه) — أياً كانت حالتها (منفَّذة كليًا أو لها رصيد متبقٍ).
    /// </summary>
    private static async Task<List<ShiftServiceLineRow>> LoadShiftServiceLinesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid shiftId, Guid branchId,
        DateTimeOffset openedAt, DateTimeOffset? until, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<ShiftServiceLineRow>(new CommandDefinition("""
            WITH shift_bookings AS (
                SELECT DISTINCT b.id
                FROM bookings b
                WHERE b.branch_id = @branchId AND b.status NOT IN ('cancelled', 'reversed')
                  AND (
                        (b.created_at >= @openedAt
                         AND (@until::timestamptz IS NULL OR b.created_at <= @until::timestamptz))
                     OR EXISTS (SELECT 1 FROM booking_executions be
                                WHERE be.booking_id = b.id AND be.branch_id = @branchId
                                  AND be.status IN ('draft', 'posted')
                                  AND (be.shift_id = @shiftId
                                       OR (be.shift_id IS NULL AND be.created_at >= @openedAt
                                           AND (@until::timestamptz IS NULL
                                                OR be.created_at <= @until::timestamptz))))
                     OR EXISTS (SELECT 1 FROM booking_payments bp
                                JOIN vouchers v ON v.id = bp.voucher_id
                                WHERE bp.booking_id = b.id AND v.branch_id = @branchId
                                  AND v.status <> 'cancelled' AND v.created_at >= @openedAt
                                  AND (@until::timestamptz IS NULL
                                       OR v.created_at <= @until::timestamptz))
                     -- تحميل غير نقدي على هذا الشفت (0283): الحجز من خدمات الشفت.
                     OR EXISTS (SELECT 1 FROM booking_charges bc
                                WHERE bc.booking_id = b.id AND bc.shift_id = @shiftId
                                  AND bc.status <> 'cancelled')
                  )
            )
            , booking_totals AS (
                -- مجاميع الحجز كله: المدفوع (عربون + مدفوعات بما فيها التحميلات)
                -- وقيمة المنفذ/المستهلك بمعيار «مستهلك» الخدمات المحجوزة.
                SELECT b.id AS booking_id,
                       b.deposit_amount + COALESCE((
                           SELECT SUM(bp2.amount) FROM booking_payments bp2
                           WHERE bp2.booking_id = b.id), 0)
                       + COALESCE((SELECT SUM(paid_amount)
                                   FROM service_transfer_paid_allocations
                                   WHERE target_booking_id = b.id AND status = 'active'), 0)
                       - COALESCE((SELECT SUM(paid_amount)
                                   FROM service_transfer_paid_allocations
                                   WHERE source_booking_id = b.id AND status = 'active'), 0)
                           AS paid_amount,
                       b.settled_amount,
                       COALESCE((SELECT SUM(refund_amount + revenue_adjustment)
                             FROM customer_account_settlement_lines
                             WHERE booking_id = b.id), 0) AS settlement_adjustment_amount,
                       COALESCE((SELECT SUM(amount)
                                 FROM external_doctor_booking_closures
                                 WHERE booking_id = b.id), 0) AS non_due_amount,
                       LEAST(GREATEST(COALESCE((
                           SELECT SUM(ROUND((GREATEST(l2.delivered_qty, l2.invoiced_qty)
                                             + l2.settled_qty)
                                            * l2.unit_price, 2))
                           FROM booking_lines l2 WHERE l2.booking_id = b.id), 0), 0),
                           b.total_amount)
                       + COALESCE((SELECT SUM(amount)
                                   FROM booking_session_supplements su
                                   WHERE su.booking_id = b.id
                                     AND su.status = 'active'), 0)
                           AS executed_value,
                       -- قيمة المنفذ العلاجي محمَّلة على الموظف المسؤول لا
                       -- العميلة، فتُخصم من مستحقها — 0367.
                       COALESCE((
                           SELECT SUM(ROUND((GREATEST(l2.delivered_qty, l2.invoiced_qty)
                                             + l2.settled_qty)
                                            * l2.unit_price, 2))
                           FROM booking_lines l2
                           WHERE l2.booking_id = b.id
                             AND l2.operation_type = 'treatment'), 0)
                           AS treatment_executed_value
                FROM bookings b
                WHERE b.id IN (SELECT id FROM shift_bookings)
            )
            SELECT l.id AS BookingLineId, b.id AS BookingId, c.name_ar AS CustomerName,
                   i.name_ar AS ItemName, e.name_ar AS EmployeeName,
                   COALESCE(e.is_senior_management, false) AS EmployeeIsSenior,
                   e.id AS EmployeeId,
                   b.booking_date AS PurchaseDate,
                   l.quantity AS Quantity, l.delivered_qty AS DeliveredQty,
                   (GREATEST(l.delivered_qty, l.invoiced_qty)
                    + l.transferred_qty + l.settled_qty) AS ConsumedQty,
                   GREATEST(GREATEST(l.quantity - l.cancelled_qty
                                     + LEAST(l.transferred_qty, 0), 0)
                            - (GREATEST(l.delivered_qty, l.invoiced_qty)
                               + l.transferred_qty + l.settled_qty), 0) AS RemainingQty,
                   l.unit_price AS UnitPrice,
                   ROUND(GREATEST(GREATEST(l.quantity - l.cancelled_qty
                                           + LEAST(l.transferred_qty, 0), 0)
                                  - (GREATEST(l.delivered_qty, l.invoiced_qty)
                                     + l.transferred_qty + l.settled_qty), 0)
                         * l.unit_price, 2) AS RemainingValue,
                   -- المستحق للمنفذ على مستوى الحجز، يُعرض مرة واحدة على أول
                   -- سطر مستهلك منه حتى لا يتكرر على كل سطر.
                   CASE WHEN (GREATEST(l.delivered_qty, l.invoiced_qty)
                              + l.settled_qty) > 0
                         AND SUM(CASE WHEN (GREATEST(l.delivered_qty, l.invoiced_qty)
                                            + l.settled_qty) > 0
                                      THEN 1 ELSE 0 END)
                             OVER (PARTITION BY b.id ORDER BY l.line_no) = 1
                        THEN GREATEST(bt.executed_value - bt.paid_amount
                                      - bt.settled_amount
                                      + bt.settlement_adjustment_amount
                                      - bt.non_due_amount
                                      - bt.treatment_executed_value, 0)
                        ELSE 0 END AS DueAmount,
                   bt.executed_value <= bt.paid_amount + bt.settled_amount
                                        - bt.settlement_adjustment_amount
                                        + bt.non_due_amount
                                        + bt.treatment_executed_value AS IsPaid,
                   l.operation_type AS OperationType
            FROM shift_bookings sb
            JOIN bookings b ON b.id = sb.id
            JOIN booking_totals bt ON bt.booking_id = b.id
            JOIN booking_lines l ON l.booking_id = b.id
            JOIN customers c ON c.id = b.customer_id
            JOIN items i ON i.id = l.item_id
            LEFT JOIN employees e ON e.id = COALESCE(l.employee_id, b.assigned_employee_id)
            ORDER BY c.name_ar, b.booking_date, l.line_no
            """, new { branchId, openedAt, until, shiftId }, tx, cancellationToken: ct));
        return rows.ToList();
    }
}
