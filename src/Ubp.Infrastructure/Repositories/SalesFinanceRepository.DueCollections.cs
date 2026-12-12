using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// شاشة «تحصيلات مستحقة» — استعلام قراءة فقط، لا يغيّر أي منطق أو دورة عمل.
/// التعريفات كما هي في تقرير الشفت (0281): المسدد = العربون + مدفوعات الحجز،
/// ومتبقي الحجز = GREATEST(الإجمالي − المسدد, 0)، وقيمة المنفذ = الكمية
/// المنفذة × سعر وحدة سطر الحجز. التنفيذات posted فقط، والحجوزات الملغاة/
/// المعكوسة مستبعدة.
/// </summary>
public sealed partial class SalesFinanceRepository
{
    // أجزاء مشتركة بين وضعي العرض (لكل جلسة / مجمّع لكل خدمة محجوزة).
    private const string DueCollectionsCtes = """
        WITH paid AS (
            SELECT b.id AS booking_id,
                   b.deposit_amount + COALESCE((
                       SELECT SUM(bp.amount) FROM booking_payments bp
                       WHERE bp.booking_id = b.id), 0) AS paid_amount
            FROM bookings b
        ),
        cumulative AS (
            -- المنفذ التراكمي لسطر الحجز وعدد جلساته منذ الشراء، حتى نهاية الفترة.
            -- عدد الجلسات منذ الشراء: تنفيذات posted لنفس سطر الحجز من تاريخ
            -- الحجز شاملاً يوم الشراء حتى نهاية الفترة (أو اليوم بلا «إلى»).
            SELECT el.booking_line_id,
                   SUM(el.quantity) AS executed_qty,
                   ROUND(SUM(el.quantity * l.unit_price), 2) AS executed_value,
                   COUNT(DISTINCT e.id) FILTER (
                       WHERE e.execution_date >= b.booking_date)::int
                       AS sessions_since_purchase
            FROM booking_execution_lines el
            JOIN booking_executions e ON e.id = el.execution_id
            JOIN booking_lines l ON l.id = el.booking_line_id
            JOIN bookings b ON b.id = l.booking_id
            WHERE e.status = 'posted' AND NOT COALESCE(e.is_reversed, false)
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
              AND b.status NOT IN ('cancelled', 'reversed')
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
        """;

    // معيار الظهور: المنفذ التراكمي أكبر من المدفوع، أو أي متبقي مستحق.
    private const string DueCollectionsCriterion = """
        WHERE CASE WHEN @anyRemaining
                   THEN GREATEST(b.total_amount - paid.paid_amount, 0) > 0
                   ELSE cum.executed_value > paid.paid_amount END
        """;

    private const string DueCollectionsAmounts = """
               l.unit_price AS UnitPrice,
               cum.executed_value AS CumulativeExecutedValue,
               b.total_amount AS BookingTotal,
               paid.paid_amount AS PaidAmount,
               GREATEST(cum.executed_value - paid.paid_amount, 0) AS DueForExecuted,
               GREATEST(b.total_amount - paid.paid_amount, 0) AS RemainingDue
        """;

    /// <summary>
    /// الخدمات المنفذة للعملاء ولم تُسدد كلياً أو جزئياً، بفلاتر الفرع وتاريخ
    /// تنفيذ الجلسة والعميل، وبخياري العرض (لكل جلسة/مجمّع) ومعيار الظهور
    /// (المنفذ أكبر من المدفوع/أي متبقي مستحق).
    /// </summary>
    public async Task<IReadOnlyList<DueCollectionRow>> ListDueCollectionsAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches, DueCollectionsFilter filter,
        CancellationToken ct = default)
    {
        var aggregated = filter.ViewMode == DueCollectionViewMode.Aggregated;
        var sql = aggregated
            ? DueCollectionsCtes + "\n" + """
            SELECT NULL::uuid AS ExecutionId, l.id AS BookingLineId, b.id AS BookingId,
                   b.doc_no AS BookingNo, p.branch_id AS BranchId, br.name_ar AS BranchName,
                   b.customer_id AS CustomerId, c.name_ar AS CustomerName,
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
                     c.name_ar, i.name_ar, b.booking_date, l.unit_price,
                     cum.executed_value, cum.sessions_since_purchase,
                     b.total_amount, paid.paid_amount
            ORDER BY ExecutionDate, CustomerName, BookingNo
            LIMIT 500
            """
            : DueCollectionsCtes + "\n" + """
            SELECT p.execution_id AS ExecutionId, l.id AS BookingLineId, b.id AS BookingId,
                   b.doc_no AS BookingNo, p.branch_id AS BranchId, br.name_ar AS BranchName,
                   b.customer_id AS CustomerId, c.name_ar AS CustomerName,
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
            LIMIT 500
            """;

        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<DueCollectionRow>(new CommandDefinition(sql,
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
    }
}
