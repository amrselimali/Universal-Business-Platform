using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// شاشة «تحصيلات مستحقة» — استعلام قراءة فقط، لا يغيّر أي منطق أو دورة عمل.
/// المعيار على مستوى الحجز كله (نفس تقرير الشفت): قيمة المنفذ فعلياً في كل
/// سطور الحجز دون التحويل الوارد/الصادر — 0315 — بسقف إجمالي الحجز، مقابل
/// المدفوع الصافي (العربون + مدفوعات الحجز والتحميلات + رصيد مدفوع منقول
/// وارد − صادر) + مبلغ التسوية حتى لا تُحسب التسوية مرتين.
/// متبقي الحجز بالمعادلة الموحدة شاملاً قيمة التحويلات الصادرة، والمستحق للمنفذ
/// = GREATEST(قيمة منفذ الحجز − المدفوع − التسوية, 0) وهو مبلغ على مستوى
/// الحجز يظهر على سطوره دون أن يدخل أي إجمالي مكرراً (إجمالي الجدول لقيمة
/// منفذ الفترة فقط). جلسات الفترة posted فقط، والملغاة/المعكوسة والعكسية REVERSAL مستبعدة،
/// وحصة الدكتور الخارجي غير المستحقة (0324) تُغلق من المستحق دون أن تكون دفعة.
/// النتائج تُقرأ 501 سطراً للكشف عن القص عند 500 دون تغيير الترتيب.
/// </summary>
public sealed partial class SalesFinanceRepository
{
    // أجزاء مشتركة بين وضعي العرض (لكل جلسة / مجمّع لكل خدمة محجوزة).
    private const string DueCollectionsCtes = """
        WITH paid AS (
            SELECT b.id AS booking_id,
                   b.deposit_amount + COALESCE((
                       SELECT SUM(bp.amount) FROM booking_payments bp
                       WHERE bp.booking_id = b.id), 0)
                   + COALESCE((SELECT SUM(paid_amount)
                               FROM service_transfer_paid_allocations
                               WHERE target_booking_id = b.id AND status = 'active'), 0)
                   - COALESCE((SELECT SUM(paid_amount)
                               FROM service_transfer_paid_allocations
                               WHERE source_booking_id = b.id AND status = 'active'), 0)
                       AS paid_amount,
                   COALESCE((SELECT SUM(transfer_value)
                             FROM service_transfer_paid_allocations
                             WHERE source_booking_id = b.id AND status = 'active'), 0)
                       AS transfer_out_value,
                   b.settled_amount,
                   COALESCE((SELECT SUM(refund_amount + revenue_adjustment)
                               FROM customer_account_settlement_lines
                               WHERE booking_id = b.id), 0)
                       AS settlement_adjustment_amount,
                   b.opening_executed_due_amount AS executed_due_amount,
                   COALESCE((SELECT SUM(amount) FROM booking_session_supplements
                             WHERE booking_id = b.id AND status = 'active'), 0)
                       AS supplement_amount,
                   COALESCE((SELECT SUM(amount)
                             FROM external_doctor_booking_closures
                             WHERE booking_id = b.id), 0) AS non_due_amount,
                   -- قيمة السطور العلاجية محمَّلة على الموظف المسؤول لا
                   -- العميلة، فتُخصم من مستحقها — 0367.
                   COALESCE((SELECT SUM(total_amount)
                             FROM booking_lines
                             WHERE booking_id = b.id
                               AND operation_type = 'treatment'), 0)
                       AS treatment_amount
            FROM bookings b
        ),
        booking_consumed AS (
            -- قيمة المنفذ/المستهلك للحجز كله بمعيار «مستهلك» الخدمات المحجوزة.
            SELECT l.booking_id,
                   LEAST(GREATEST(SUM(ROUND((GREATEST(l.delivered_qty, l.invoiced_qty)
                                             + l.settled_qty)
                                            * l.unit_price, 2)), 0),
                         MAX(b.total_amount))
                   + COALESCE((SELECT SUM(amount) FROM booking_session_supplements su
                               WHERE su.booking_id = l.booking_id
                                 AND su.status = 'active'), 0) AS executed_value,
                   COALESCE(SUM(ROUND((GREATEST(l.delivered_qty, l.invoiced_qty)
                                        + l.settled_qty)
                                       * l.unit_price, 2))
                            FILTER (WHERE l.operation_type = 'treatment'), 0)
                       AS treatment_executed_value
            FROM booking_lines l
            JOIN bookings b ON b.id = l.booking_id
            GROUP BY l.booking_id
        ),
        cumulative AS (
            -- المنفذ التراكمي لسطر الحجز وعدد جلساته منذ الشراء، حتى نهاية الفترة.
            -- عدد الجلسات منذ الشراء: تنفيذات posted لنفس سطر الحجز من تاريخ
            -- الحجز شاملاً يوم الشراء حتى نهاية الفترة (أو اليوم بلا «إلى»).
            SELECT el.booking_line_id,
                   COUNT(DISTINCT e.id) FILTER (
                       WHERE e.execution_date >= b.booking_date)::int
                       AS sessions_since_purchase
            FROM booking_execution_lines el
            JOIN booking_executions e ON e.id = el.execution_id
            JOIN booking_lines l ON l.id = el.booking_line_id
            JOIN bookings b ON b.id = l.booking_id
            WHERE e.status = 'posted' AND NOT COALESCE(e.is_reversed, false)
              AND e.execution_type NOT IN ('REVERSAL', 'SUPPLEMENT')
              AND e.execution_date <= @asOf::date
            GROUP BY el.booking_line_id
        ),
        period_sessions AS (
            -- جلسات التنفيذ داخل فلاتر الشاشة (الفرع/التاريخ/العميل).
            SELECT e.id AS execution_id, e.execution_date, e.branch_id,
                   el.booking_line_id, el.quantity
            FROM booking_execution_lines el
            JOIN booking_executions e ON e.id = el.execution_id
            JOIN booking_lines l ON l.id = el.booking_line_id
            JOIN bookings b ON b.id = l.booking_id
            WHERE e.status = 'posted' AND NOT COALESCE(e.is_reversed, false)
              AND e.execution_type NOT IN ('REVERSAL', 'SUPPLEMENT')
              AND b.status NOT IN ('draft', 'cancelled', 'reversed')
              AND b.source <> 'appointment'
              AND (@allBranches OR e.branch_id = ANY(@branchIds))
              AND (@from::date IS NULL OR e.execution_date >= @from::date)
              AND (@to::date IS NULL OR e.execution_date <= @to::date)
              AND (@customerId::uuid IS NULL OR b.customer_id = @customerId::uuid)
        )
        """;

    private const string DueCollectionsJoins = """
        JOIN booking_lines l ON l.id = p.booking_line_id
        JOIN bookings b ON b.id = l.booking_id
        JOIN customers c ON c.id = b.customer_id
        JOIN items i ON i.id = l.item_id
        JOIN branches br ON br.id = p.branch_id
        JOIN paid ON paid.booking_id = b.id
        JOIN cumulative cum ON cum.booking_line_id = l.id
        JOIN booking_consumed bc ON bc.booking_id = b.id
        """;

    // معيار الظهور على مستوى الحجز: قيمة منفذ الحجز أكبر من المدفوع + التسوية،
    // أو أي متبقي مستحق بعد المدفوع والتسوية.
    private const string DueCollectionsCriterion = """
        WHERE CASE WHEN @anyRemaining
                   THEN GREATEST(b.total_amount + paid.supplement_amount
                                 + paid.executed_due_amount - paid.paid_amount
                                 - paid.settled_amount
                                 + paid.settlement_adjustment_amount - paid.non_due_amount
                                 - paid.treatment_amount
                                 - paid.transfer_out_value, 0) > 0
                   ELSE bc.executed_value > paid.paid_amount + paid.settled_amount
                        - paid.settlement_adjustment_amount
                        + paid.non_due_amount + bc.treatment_executed_value END
        """;

    private const string DueCollectionsAmounts = """
               l.unit_price AS UnitPrice,
               bc.executed_value AS CumulativeExecutedValue,
               b.total_amount AS BookingTotal,
               paid.paid_amount AS PaidAmount,
               GREATEST(bc.executed_value + paid.executed_due_amount - paid.paid_amount
                        - paid.settled_amount + paid.settlement_adjustment_amount
                        - paid.non_due_amount
                        - bc.treatment_executed_value, 0) AS DueForExecuted,
               GREATEST(b.total_amount + paid.supplement_amount
                        + paid.executed_due_amount - paid.paid_amount
                        - paid.settled_amount + paid.settlement_adjustment_amount
                        - paid.non_due_amount
                        - paid.treatment_amount
                        - paid.transfer_out_value, 0) AS RemainingDue
        """;

    /// <summary>
    /// الخدمات المنفذة للعملاء ولم تُسدد كلياً أو جزئياً، بفلاتر الفرع وتاريخ
    /// تنفيذ الجلسة والعميل، وبخياري العرض (لكل جلسة/مجمّع) ومعيار الظهور
    /// (المنفذ أكبر من المدفوع/أي متبقي مستحق).
    /// </summary>
    public async Task<DueCollectionsResult> ListDueCollectionsAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches, DueCollectionsFilter filter,
        CancellationToken ct = default)
    {
        var aggregated = filter.ViewMode == DueCollectionViewMode.Aggregated;
        var sql = aggregated
            ? DueCollectionsCtes + "\n" + """
            SELECT NULL::uuid AS ExecutionId, l.id AS BookingLineId, b.id AS BookingId,
                   b.doc_no AS BookingNo, p.branch_id AS BranchId, br.name_ar AS BranchName,
                   b.customer_id AS CustomerId, c.name_ar AS CustomerName,
                   (SELECT NULLIF(BTRIM(c.custom_fields ->> d.field_key), '')
                    FROM custom_field_definitions d
                    WHERE d.entity_name = 'customers' AND d.is_active
                      AND (d.field_key ILIKE '%paper%'
                           OR d.field_key ILIKE '%waraq%'
                           OR d.label_ar LIKE '%ورق%'
                           OR d.label_en ILIKE '%paper%')
                    ORDER BY d.sort_order, d.field_key LIMIT 1) AS CustomerPaperCode,
                   i.name_ar AS ItemName, b.booking_date AS BookingDate,
                   MAX(p.execution_date) AS ExecutionDate,
                   MIN(p.execution_date) AS FirstExecutionDate,
                   COUNT(DISTINCT p.execution_id)::int AS PeriodSessionCount,
                   cum.sessions_since_purchase AS SessionsSincePurchase,
                   SUM(p.quantity) AS ExecutedQty,
                   ROUND(SUM(p.quantity) * l.unit_price, 2) AS ExecutedValue,
            """ + DueCollectionsAmounts + "\n" + """
            FROM period_sessions p
            """ + "\n" + DueCollectionsJoins + "\n" + DueCollectionsCriterion + "\n" + """
            GROUP BY l.id, b.id, b.doc_no, p.branch_id, br.name_ar, b.customer_id,
                     c.name_ar, c.custom_fields, i.name_ar, b.booking_date, l.unit_price,
                     bc.executed_value, cum.sessions_since_purchase,
                     b.total_amount, paid.paid_amount, paid.settled_amount,
                     paid.settlement_adjustment_amount, paid.non_due_amount,
                     paid.treatment_amount, bc.treatment_executed_value,
                     paid.transfer_out_value, paid.executed_due_amount, paid.supplement_amount
            ORDER BY ExecutionDate, CustomerName, BookingNo
            LIMIT 501
            """
            : DueCollectionsCtes + "\n" + """
            SELECT p.execution_id AS ExecutionId, l.id AS BookingLineId, b.id AS BookingId,
                   b.doc_no AS BookingNo, p.branch_id AS BranchId, br.name_ar AS BranchName,
                   b.customer_id AS CustomerId, c.name_ar AS CustomerName,
                   (SELECT NULLIF(BTRIM(c.custom_fields ->> d.field_key), '')
                    FROM custom_field_definitions d
                    WHERE d.entity_name = 'customers' AND d.is_active
                      AND (d.field_key ILIKE '%paper%'
                           OR d.field_key ILIKE '%waraq%'
                           OR d.label_ar LIKE '%ورق%'
                           OR d.label_en ILIKE '%paper%')
                    ORDER BY d.sort_order, d.field_key LIMIT 1) AS CustomerPaperCode,
                   i.name_ar AS ItemName, b.booking_date AS BookingDate,
                   p.execution_date AS ExecutionDate,
                   p.execution_date AS FirstExecutionDate,
                   1 AS PeriodSessionCount,
                   cum.sessions_since_purchase AS SessionsSincePurchase,
                   p.quantity AS ExecutedQty,
                   ROUND(p.quantity * l.unit_price, 2) AS ExecutedValue,
            """ + DueCollectionsAmounts + "\n" + """
            FROM period_sessions p
            """ + "\n" + DueCollectionsJoins + "\n" + DueCollectionsCriterion + "\n" + """
            ORDER BY p.execution_date, c.name_ar, b.doc_no
            LIMIT 501
            """;

        await using var connection = await _factory.OpenAsync(ct);
        var rows = (await connection.QueryAsync<DueCollectionRow>(new CommandDefinition(sql,
            new
            {
                branchIds = branchIds.ToArray(),
                allBranches,
                customerId = filter.CustomerId,
                from = filter.From,
                to = filter.To,
                asOf = filter.To ?? DateTime.Today,
                anyRemaining = filter.Criterion == DueCollectionCriterion.AnyRemainingDue
            }, cancellationToken: ct))).ToList();
        // القص عند 500 مع كشف التجاوز من السطر 501 دون تغيير الترتيب.
        return new DueCollectionsResult
        {
            Rows = rows.Take(500).ToList(),
            IsTruncated = rows.Count > 500
        };
    }
}
