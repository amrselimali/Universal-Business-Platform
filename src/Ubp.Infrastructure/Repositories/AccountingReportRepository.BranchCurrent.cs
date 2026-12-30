using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class AccountingReportRepository
{
    /// <summary>
    /// كشف حساب الجاري بين فرعين من مستندات «تحويل لفرع آخر» المرحّلة
    /// نفسها (0379) بلا جدول أرصدة منفصل: قيمة التحويل هي ما حُمّل على
    /// الجاري في قيديه (المدفوع أو المستحق المنقول + الدفعة المقدمة
    /// المنقولة)، فالصادر من الفرع المختار مدين له على المقابل والوارد
    /// إليه دائن عليه للمقابل. رصيد أول المدة صافي ما قبل «من».
    /// </summary>
    public async Task<BranchCurrentStatementReport> BranchCurrentStatementAsync(
        Guid branchId, Guid counterBranchId, DateTime from, DateTime to,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var names = (await connection.QueryAsync<(Guid Id, string Name)>(
            new CommandDefinition("""
            SELECT id, name_ar FROM branches WHERE id IN (@branchId, @counterBranchId)
            """, new { branchId, counterBranchId }, cancellationToken: ct))).ToList();
        var report = new BranchCurrentStatementReport
        {
            BranchId = branchId, CounterBranchId = counterBranchId,
            BranchName = names.FirstOrDefault(b => b.Id == branchId).Name ?? "",
            CounterBranchName =
                names.FirstOrDefault(b => b.Id == counterBranchId).Name ?? "",
            From = from, To = to
        };
        if (names.Count < 2) return report;

        const string transfers = """
            FROM customer_account_settlements s
            """;
        const string pair = """
            s.settlement_type = 'branch_transfer' AND s.status = 'posted'
              AND ((s.branch_id = @branchId AND s.target_branch_id = @counterBranchId)
                   OR (s.branch_id = @counterBranchId
                       AND s.target_branch_id = @branchId))
            """;
        const string amount =
            "(ABS(s.total_refund) + s.transfer_advance_amount)";

        report.OpeningBalance = await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition($"""
            SELECT COALESCE(SUM(CASE WHEN s.branch_id = @branchId
                                     THEN {amount} ELSE -{amount} END), 0)
            {transfers} WHERE {pair} AND s.doc_date < @from::date
            """, new { branchId, counterBranchId, from }, cancellationToken: ct));

        var rows = (await connection.QueryAsync<BranchCurrentStatementRow>(
            new CommandDefinition($"""
            SELECT s.id AS SettlementId, s.doc_date AS DocDate,
                   b.doc_no AS DocumentNo,
                   CASE WHEN s.branch_id = @branchId THEN se.entry_no
                        ELSE te.entry_no END AS EntryNo,
                   CASE WHEN s.branch_id = @branchId THEN c.name_ar
                        ELSE tc.name_ar END AS CustomerName,
                   CASE WHEN s.branch_id = @branchId THEN tc.name_ar
                        ELSE c.name_ar END AS CounterCustomerName,
                   (s.branch_id = @branchId) AS IsOutgoing,
                   CASE WHEN s.branch_id = @branchId THEN {amount}
                        ELSE 0 END AS Debit,
                   CASE WHEN s.branch_id = @branchId THEN 0
                        ELSE {amount} END AS Credit
            {transfers}
            JOIN customers c ON c.id = s.customer_id
            JOIN customers tc ON tc.id = s.target_customer_id
            LEFT JOIN bookings b ON b.id = s.new_booking_id
            LEFT JOIN journal_entries se ON se.id = s.journal_entry_id
            LEFT JOIN journal_entries te ON te.id = s.target_journal_entry_id
            WHERE {pair} AND s.doc_date BETWEEN @from::date AND @to::date
            ORDER BY s.doc_date, s.created_at, s.id
            """, new { branchId, counterBranchId, from, to },
            cancellationToken: ct))).ToList();

        var running = report.OpeningBalance;
        foreach (var row in rows)
        {
            running += row.Debit - row.Credit;
            row.RunningBalance = running;
        }
        report.Rows = rows;
        report.TotalDebit = rows.Sum(r => r.Debit);
        report.TotalCredit = rows.Sum(r => r.Credit);
        return report;
    }
}
