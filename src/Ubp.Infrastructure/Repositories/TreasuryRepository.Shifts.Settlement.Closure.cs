namespace Ubp.Infrastructure.Repositories;

/// <summary>هدف تخصيص/إغلاق حصة الدكتور الخارجي من التنفيذ الفعّال — 0324.</summary>
public sealed partial class TreasuryRepository
{
    // التنفيذ الفعّال فقط: لا أصل معكوس ولا REVERSAL. المعدّل المنسوب بسلسلة
    // parent_execution_id إلى تنفيذ في شفت الدكتور يبقى هدفاً لهذا الشفت حتى
    // لو رُحّل في شفت لاحق بعد اعتماد المراجعة — 0324.
    private const string DoctorTargetsSql = """
        WITH RECURSIVE chain AS (
            SELECT be.id AS execution_id, be.parent_execution_id,
                   be.shift_id, be.created_at, be.booking_id
            FROM booking_executions be
            JOIN bookings b ON b.id = be.booking_id
            WHERE b.customer_id = @customerId AND be.branch_id = @branchId
              AND be.status IN ('draft', 'posted')
              AND NOT COALESCE(be.is_reversed, false)
              AND be.execution_type <> 'REVERSAL'
            UNION ALL
            SELECT c.execution_id, p.parent_execution_id,
                   p.shift_id, p.created_at, c.booking_id
            FROM chain c
            JOIN booking_executions p ON p.id = c.parent_execution_id
        ), effective_executions AS (
            SELECT execution_id, booking_id
            FROM chain
            GROUP BY execution_id, booking_id
            HAVING BOOL_OR(shift_id = @shiftId
                           OR (shift_id IS NULL AND created_at >= @openedAt
                               AND (@until::timestamptz IS NULL
                                    OR created_at <= @until::timestamptz)))
        ), effective AS (
            SELECT ee.booking_id, MIN(be.created_at) AS first_at,
                   COALESCE(SUM(CASE WHEN be.execution_type = 'SUPPLEMENT'
                                     THEN el.total_amount
                                     ELSE ROUND(el.quantity * bl.unit_price, 2) END), 0)
                       AS gross_value,
                   COALESCE(SUM(CASE WHEN bl.operation_type = 'gift' THEN 0
                                     ELSE el.net_amount END), 0) AS net_value
            FROM effective_executions ee
            JOIN booking_executions be ON be.id = ee.execution_id
            JOIN booking_execution_lines el ON el.execution_id = be.id
            JOIN booking_lines bl ON bl.id = el.booking_line_id
            GROUP BY ee.booking_id
        ), totals AS (
            SELECT b.id AS booking_id,
                   LEAST(GREATEST(COALESCE((
                       SELECT SUM(ROUND((GREATEST(l.delivered_qty, l.invoiced_qty)
                                         + l.settled_qty) * l.unit_price, 2))
                       FROM booking_lines l WHERE l.booking_id = b.id), 0), 0),
                       b.total_amount)
                   + COALESCE((SELECT SUM(amount)
                               FROM booking_session_supplements su
                               WHERE su.booking_id = b.id
                                 AND su.status = 'active'), 0) AS executed_value,
                   bb.paid_amount, b.settled_amount, bb.remaining_amount,
                   bb.settlement_adjustment_amount,
                   bb.non_due_amount,
                   COALESCE((SELECT SUM(amount)
                             FROM external_doctor_booking_closures
                             WHERE booking_id = b.id AND shift_id = @shiftId), 0)
                       AS shift_closure_amount,
                   COALESCE((SELECT SUM(amount) FROM booking_payments
                             WHERE booking_id = b.id
                               AND allocation_kind IN
                                   ('external_doctor_advance',
                                    'external_doctor_settlement')), 0)
                       AS doctor_allocated_before
            FROM bookings b
            JOIN v_customer_booking_balances bb ON bb.booking_id = b.id
            WHERE b.branch_id = @branchId AND b.customer_id = @customerId
              AND b.status NOT IN ('cancelled', 'reversed')
        )
        SELECT b.id AS BookingId, COALESCE(b.doc_no, '') AS BookingNo,
               GREATEST(t.executed_value - t.paid_amount - t.settled_amount
                        + t.settlement_adjustment_amount
                        - t.non_due_amount, 0) AS ExecutedDue,
               t.remaining_amount AS RemainingDue,
               COALESCE(e.gross_value, 0) AS GrossExecutedValue,
               COALESCE(e.net_value, 0) AS EffectiveNetAmount,
               t.paid_amount AS PaidAmount,
               t.doctor_allocated_before AS DoctorAllocatedBefore,
               t.settled_amount AS SettledAmount,
               t.non_due_amount AS ExistingClosureAmount,
               t.shift_closure_amount AS ExistingShiftClosureAmount
        FROM bookings b
        JOIN totals t ON t.booking_id = b.id
        JOIN v_customer_booking_balances bb ON bb.booking_id = b.id
        LEFT JOIN effective e ON e.booking_id = b.id
        """;
}
