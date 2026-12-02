using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class AccountingReportRepository
{
    /// <summary>
    /// الحسابات المرتبطة بمستندات (مصدر غير يدوي): إجمالي مدين/دائن قيود المستندات لكل حساب
    /// خلال **الفترة** مقابل كل القيود المرحّلة على الحساب في نفس الفترة؛ الفرق = القيود
    /// اليدوية على الحساب — 0080/0229.
    /// </summary>
    public async Task<IReadOnlyList<DocumentAccountRow>> DocumentAccountsAsync(
        Guid[] branchIds, DateTime from, DateTime to, CancellationToken ct = default)
    {
        const string sql = """
            SELECT a.id AS AccountId, a.code AS Code, a.name_ar AS NameAr,
                   COALESCE(d.debit, 0) AS DocumentDebit,
                   COALESCE(d.credit, 0) AS DocumentCredit,
                   COALESCE(g.debit, 0) AS GlDebit,
                   COALESCE(g.credit, 0) AS GlCredit
            FROM accounts a
            LEFT JOIN (
                SELECT l.account_id, SUM(l.debit) AS debit, SUM(l.credit) AS credit
                FROM journal_entry_lines l
                JOIN journal_entries e ON e.id = l.entry_id
                WHERE e.status = 'posted' AND e.source_type <> 'manual'
                  AND l.entry_date BETWEEN @from AND @to
                  AND (@allBranches OR e.branch_id = ANY(@branchIds))
                GROUP BY l.account_id
            ) d ON d.account_id = a.id
            LEFT JOIN (
                SELECT l.account_id, SUM(l.debit) AS debit, SUM(l.credit) AS credit
                FROM journal_entry_lines l
                JOIN journal_entries e ON e.id = l.entry_id
                WHERE e.status = 'posted'
                  AND l.entry_date BETWEEN @from AND @to
                  AND (@allBranches OR e.branch_id = ANY(@branchIds))
                GROUP BY l.account_id
            ) g ON g.account_id = a.id
            -- يُعرض الحساب إن كان له أي نشاط في الفترة (مستندات أو قيود)،
            -- حتى تظهر الحسابات التي كل حركتها يدوية بفرقها — 0229.
            WHERE d.account_id IS NOT NULL OR g.account_id IS NOT NULL
            ORDER BY a.code
            """;
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<DocumentAccountRow>(new CommandDefinition(sql,
            new { branchIds, allBranches = branchIds.Length == 0, from = from.Date, to = to.Date },
            cancellationToken: ct))).ToList();
    }

    /// <summary>تفاصيل فرق حساب: القيود اليدوية خلال الفترة (هي مصدر الفرق بالكامل).</summary>
    public async Task<ReconciliationDetail?> GetDocumentAccountDetailAsync(Guid accountId,
        Guid[] branchIds, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var row = (await connection.QuerySingleOrDefaultAsync<(Guid AccountId, string Code,
            string NameAr, decimal DocNet, decimal GlNet)>(new CommandDefinition("""
            SELECT a.id AS AccountId, a.code AS Code, a.name_ar AS NameAr,
                   COALESCE(SUM(l.debit - l.credit) FILTER (
                       WHERE e.id IS NOT NULL AND e.source_type <> 'manual'), 0) AS DocNet,
                   COALESCE(SUM(l.debit - l.credit) FILTER (WHERE e.id IS NOT NULL), 0) AS GlNet
            FROM accounts a
            LEFT JOIN journal_entry_lines l ON l.account_id = a.id
            LEFT JOIN journal_entries e ON e.id = l.entry_id AND e.status = 'posted'
                 AND l.entry_date BETWEEN @from AND @to
                 AND (@allBranches OR e.branch_id = ANY(@branchIds))
            WHERE a.id = @accountId
            GROUP BY a.id, a.code, a.name_ar
            """, new { accountId, branchIds, allBranches = branchIds.Length == 0,
                from = from.Date, to = to.Date }, cancellationToken: ct)));
        if (row.AccountId == Guid.Empty) return null;

        var detail = new ReconciliationDetail
        {
            Key = "account", Title = row.Code + " " + row.NameAr,
            From = from.Date, To = to.Date,
            DocumentValue = row.DocNet, GlValue = row.GlNet
        };

        var manual = (await connection.QueryAsync<(string? DocNo, DateTime DocDate,
            string Description, decimal Net)>(new CommandDefinition("""
            SELECT e.reference AS DocNo, e.entry_date::timestamp AS DocDate,
                   COALESCE(e.description, '') AS Description,
                   ROUND(SUM(l.debit - l.credit), 2) AS Net
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.status = 'posted' AND e.source_type = 'manual'
              AND l.account_id = @accountId AND l.entry_date BETWEEN @from AND @to
              AND (@allBranches OR e.branch_id = ANY(@branchIds))
            GROUP BY e.id, e.reference, e.entry_date, e.description, e.created_at
            ORDER BY e.entry_date
            """, new { accountId, branchIds, allBranches = branchIds.Length == 0,
                from = from.Date, to = to.Date }, cancellationToken: ct))).ToList();

        var manualNet = Math.Round(manual.Sum(x => x.Net), 2, MidpointRounding.AwayFromZero);
        // الفرق = المستندات − الأستاذ = سالب صافي القيود اليدوية، وهذه هي المكوّن الوحيد.
        detail.Components = new List<ReconciliationComponent>
        {
            new() { Key = "manual_entries",
                Amount = Math.Round(-manualNet, 2, MidpointRounding.AwayFromZero) }
        };
        detail.Items = manual.Select(x => new ReconciliationItem
        {
            Kind = "manual_entry", DocNo = x.DocNo, DocDate = x.DocDate.Date,
            Status = "posted", Description = x.Description,
            Amount = Math.Round(-x.Net, 2, MidpointRounding.AwayFromZero)
        }).ToList();
        return detail;
    }
}
