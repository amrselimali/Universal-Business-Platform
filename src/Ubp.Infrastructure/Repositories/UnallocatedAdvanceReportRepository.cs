using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// حصر «الدفعات المقدمة غير المخصصة» وكشف حركاتها — 0362.
/// المصدر دفتر الحركات وحده: سطر لكل حركة إيداع مرتبطة بسندها،
/// والمخصص/المسترد من حركاتها الفرعية النشطة، فالمتبقي يطابق
/// رصيد العميلة في الفرع ولا يختلط بسندات القبض العامة.
/// </summary>
public interface IUnallocatedAdvanceReportRepository
{
    Task<IReadOnlyList<UnallocatedAdvanceReportRow>> ListAsync(
        DateOnly from, DateOnly to, Guid[] branchIds, string? customerSearch,
        string? status, CancellationToken ct = default);

    Task<IReadOnlyList<UnallocatedAdvanceMovementRow>> MovementsAsync(
        Guid branchId, Guid customerId, CancellationToken ct = default);
}

public sealed class UnallocatedAdvanceReportRepository
    : IUnallocatedAdvanceReportRepository
{
    private readonly IDbConnectionFactory _factory;

    public UnallocatedAdvanceReportRepository(IDbConnectionFactory factory) =>
        _factory = factory;

    public async Task<IReadOnlyList<UnallocatedAdvanceReportRow>> ListAsync(
        DateOnly from, DateOnly to, Guid[] branchIds, string? customerSearch,
        string? status, CancellationToken ct = default)
    {
        const string sql = """
            SELECT m.id AS MovementId, m.customer_id AS CustomerId,
                   c.name_ar AS CustomerName, m.branch_id AS BranchId,
                   b.name_ar AS BranchName, v.id AS VoucherId,
                   v.doc_no AS VoucherNo,
                   COALESCE(v.doc_date, m.created_at::date) AS VoucherDate,
                   m.amount AS NetAmount,
                   COALESCE(-SUM(child.amount) FILTER (
                       WHERE child.movement_type = 'allocation'), 0)
                       AS AllocatedAmount,
                   COALESCE(-SUM(child.amount) FILTER (
                       WHERE child.movement_type = 'refund'), 0)
                       AS RefundedAmount,
                   CASE WHEN COALESCE(v.is_reversed, false)
                             OR v.status = 'cancelled'
                             OR m.status = 'reversed' THEN 0
                        ELSE m.amount + COALESCE(SUM(child.amount), 0) END
                       AS RemainingAmount,
                   CASE WHEN COALESCE(v.is_reversed, false)
                             OR v.status = 'cancelled'
                             OR m.status = 'reversed' THEN 'reversed'
                        ELSE COALESCE(v.status, 'draft') END AS Status
            FROM customer_unallocated_advance_movements m
            LEFT JOIN vouchers v ON v.id = m.voucher_id
            JOIN customers c ON c.id = m.customer_id
            JOIN branches b ON b.id = m.branch_id
            LEFT JOIN customer_unallocated_advance_movements child
                   ON child.source_movement_id = m.id
                  AND child.status = 'active'
            WHERE m.movement_type = 'deposit'
              AND COALESCE(v.doc_date, m.created_at::date) BETWEEN @from AND @to
              AND (@allBranches OR m.branch_id = ANY(@branchIds))
              AND (@search = '' OR c.search_text
                   LIKE '%' || normalize_search(@search) || '%')
            GROUP BY m.id, c.name_ar, b.name_ar, v.id
            HAVING @status = '' OR
                   (CASE WHEN COALESCE(v.is_reversed, false)
                              OR v.status = 'cancelled'
                              OR m.status = 'reversed' THEN 'reversed'
                         ELSE COALESCE(v.status, 'draft') END) = @status
            ORDER BY COALESCE(v.doc_date, m.created_at::date) DESC,
                     v.doc_no DESC, m.created_at DESC
            """;
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<UnallocatedAdvanceReportRow>(
            new CommandDefinition(sql, new
            {
                from = from.ToDateTime(TimeOnly.MinValue),
                to = to.ToDateTime(TimeOnly.MinValue),
                branchIds, allBranches = branchIds.Length == 0,
                search = (customerSearch ?? string.Empty).Trim(),
                status = (status ?? string.Empty).Trim()
            }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<UnallocatedAdvanceMovementRow>> MovementsAsync(
        Guid branchId, Guid customerId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT m.id AS MovementId, m.created_at AS CreatedAt,
                   m.movement_type AS MovementType, m.source_kind AS SourceKind,
                   m.amount AS Amount, m.status AS Status,
                   v.doc_no AS VoucherNo,
                   COALESCE(u.name, u.username) AS UserName,
                   s.code AS ShiftCode, bk.doc_no AS BookingNo,
                   (SELECT string_agg(DISTINCT i.name_ar, '، ')
                      FROM booking_lines bl
                      JOIN items i ON i.id = bl.item_id
                     WHERE bl.booking_id = m.booking_id) AS ServiceName,
                   d.doc_no AS DocumentNo, m.notes AS Notes
            FROM customer_unallocated_advance_movements m
            LEFT JOIN vouchers v ON v.id = m.voucher_id
            LEFT JOIN users u ON u.id = m.created_by
            LEFT JOIN cashier_shifts s ON s.id = v.shift_id
            LEFT JOIN bookings bk ON bk.id = m.booking_id
            LEFT JOIN commercial_documents d ON d.id = m.target_document_id
            WHERE m.branch_id = @branchId AND m.customer_id = @customerId
            ORDER BY m.created_at, m.id
            """;
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<UnallocatedAdvanceMovementRow>(
            new CommandDefinition(sql, new { branchId, customerId },
                cancellationToken: ct));
        return rows.ToList();
    }
}
