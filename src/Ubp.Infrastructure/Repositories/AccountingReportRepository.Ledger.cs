using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class AccountingReportRepository
{
    /// <summary>
    /// كشف الأستاذ: رصيد سابق من gl_balances + حركات الفترة بـ keyset pagination
    /// على (entry_date, id) — لا OFFSET ولا إعادة حساب للأرصدة على كل صفحة.
    /// يدعم عدة فروع (8ج) مع توافق خلفي مع <see cref="LedgerRequest.BranchId"/>.
    /// </summary>
    public async Task<LedgerPage> LedgerAsync(LedgerRequest request, CancellationToken ct = default)
    {
        var take = request.PageSize is < 1 or > 200 ? 50 : request.PageSize;
        var cursorId = request.Cursor?.LineId ?? Guid.Empty;
        var branchIds = request.BranchIds is { Length: > 0 }
            ? request.BranchIds
            : request.BranchId is { } single ? new[] { single } : Array.Empty<Guid>();

        await using var connection = await _factory.OpenAsync(ct);

        var account = await connection.QuerySingleOrDefaultAsync<AccountHead>(new CommandDefinition(
            "SELECT id AS Id, code AS Code, path AS Path, name_ar AS NameAr FROM accounts WHERE id = @id",
            new { id = request.AccountId }, cancellationToken: ct));
        if (account is null) return new LedgerPage();

        // الرصيد السابق: نفس منطق fn_gl_opening_balance لكن بمصفوفة فروع (8ج).
        var opening = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT coalesce(sum(b.debit - b.credit), 0)
            FROM gl_balances b
            JOIN accounts a ON a.id = b.account_id
            WHERE b.period_month < date_trunc('month', @from::date)::date
              AND (CASE WHEN @includeChildren THEN a.path LIKE @path || '%'
                        ELSE b.account_id = @accountId END)
              AND (cardinality(@branchIds) = 0 OR b.branch_id = ANY(@branchIds))
            """, new { accountId = request.AccountId, branchIds, from = request.From,
                       includeChildren = request.IncludeChildren, path = account.Path },
            cancellationToken: ct));

        var totals = await connection.QuerySingleAsync<LedgerTotals>(new CommandDefinition("""
            SELECT coalesce(sum(b.debit), 0) AS Debit,
                   coalesce(sum(b.credit), 0) AS Credit
            FROM gl_balances b
            JOIN accounts a ON a.id = b.account_id
            WHERE b.period_month BETWEEN date_trunc('month', @from::date)::date
                                     AND date_trunc('month', @to::date)::date
              AND (CASE WHEN @includeChildren THEN a.path LIKE @path || '%'
                        ELSE b.account_id = @accountId END)
              AND (cardinality(@branchIds) = 0 OR b.branch_id = ANY(@branchIds))
            """, new
        {
            from = request.From, to = request.To, path = account.Path,
            accountId = request.AccountId, includeChildren = request.IncludeChildren,
            branchIds
        }, cancellationToken: ct));

        // قيود مسودة على نفس الحساب/الفروع/الفترة: لا تظهر في الحركة ولا في الميزان قبل الترحيل.
        var drafts = await connection.QuerySingleAsync<(int Entries, decimal Debit, decimal Credit)>(
            new CommandDefinition("""
            SELECT count(DISTINCT l.entry_id) AS Entries,
                   coalesce(sum(l.debit), 0) AS Debit,
                   coalesce(sum(l.credit), 0) AS Credit
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id AND e.status = 'draft'
            JOIN accounts a ON a.id = l.account_id
            WHERE l.entry_date BETWEEN @from::date AND @to::date
              AND (CASE WHEN @includeChildren THEN a.path LIKE @path || '%'
                        ELSE l.account_id = @accountId END)
              AND (cardinality(@branchIds) = 0 OR l.branch_id = ANY(@branchIds))
            """, new
        {
            from = request.From, to = request.To, path = account.Path,
            accountId = request.AccountId, includeChildren = request.IncludeChildren, branchIds
        }, cancellationToken: ct));

        var rows = (await connection.QueryAsync<LedgerRow>(new CommandDefinition("""
            SELECT l.id AS LineId, e.id AS EntryId, e.entry_no AS EntryNo,
                   l.entry_date AS EntryDate, j.code AS JournalCode, l.description AS Description,
                   e.reference AS Reference, a.code AS AccountCode, a.name_ar AS AccountName,
                   cc.name_ar AS CostCenterName,
                   coalesce(cu.name_ar, su.name_ar) AS PartyName,
                   COALESCE(
                       -- سلف الموظفين: الموظف من مستند السلفة المصدر
                       (SELECT CASE WHEN emp.is_senior_management
                                         AND NOT @canViewSenior
                                    THEN 'موظف إدارة عليا' ELSE emp.name_ar END
                        FROM employee_advances ea
                        JOIN employees emp ON emp.id = ea.employee_id
                        WHERE e.source_type = 'employee_advance' AND ea.id = e.source_id),
                       -- تنفيذ الخدمات (علاجي/شكاوى): الموظف المسؤول ثم موظف بند الحجز
                       (SELECT CASE
                                   WHEN resp.id IS NOT NULL THEN
                                       CASE WHEN resp.is_senior_management
                                                 AND NOT @canViewSenior
                                            THEN 'موظف إدارة عليا' ELSE resp.name_ar END
                                   ELSE
                                       CASE WHEN le.is_senior_management
                                                 AND NOT @canViewSenior
                                            THEN 'موظف إدارة عليا' ELSE le.name_ar END
                               END
                        FROM booking_execution_lines el
                        JOIN booking_lines bl ON bl.id = el.booking_line_id
                        JOIN bookings b ON b.id = bl.booking_id
                        LEFT JOIN employees resp ON resp.id = b.assigned_employee_id
                        LEFT JOIN employees le ON le.id = bl.employee_id
                        WHERE e.source_type = 'execution' AND el.id = e.source_id),
                       -- تسويات السلف: الموظف صاحب التسوية — 0226
                       (SELECT CASE WHEN emp.is_senior_management
                                         AND NOT @canViewSenior
                                    THEN 'موظف إدارة عليا' ELSE emp.name_ar END
                        FROM employee_advance_settlements s
                        JOIN employees emp ON emp.id = s.employee_id
                        WHERE e.source_type = 'employee_advance_settlement' AND s.id = e.source_id)
                   ) AS EmployeeName,
                   l.debit AS Debit, l.credit AS Credit
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id AND e.status = 'posted'
            JOIN accounts a ON a.id = l.account_id
            JOIN journals j ON j.id = e.journal_id
            LEFT JOIN cost_centers cc ON cc.id = l.cost_center_id
            LEFT JOIN customers cu ON cu.id = l.customer_id
            LEFT JOIN suppliers su ON su.id = l.supplier_id
            WHERE l.is_posted
              AND l.entry_date BETWEEN @from::date AND @to::date
              AND (CASE WHEN @includeChildren THEN a.path LIKE @path || '%'
                        ELSE l.account_id = @accountId END)
              AND (cardinality(@branchIds) = 0 OR l.branch_id = ANY(@branchIds))
              AND (@cursorDate::date IS NULL
                   OR (l.entry_date, l.id) > (@cursorDate::date, @cursorId::uuid))
            ORDER BY l.entry_date, l.id
            LIMIT @take
            """, new
        {
            from = request.From, to = request.To, path = account.Path,
            accountId = request.AccountId, includeChildren = request.IncludeChildren,
            branchIds, cursorDate = request.Cursor?.EntryDate, cursorId,
            canViewSenior = request.CanViewSeniorManagement,
            take = take + 1
        }, cancellationToken: ct))).ToList();

        var hasMore = rows.Count > take;
        if (hasMore) rows.RemoveAt(rows.Count - 1);

        var running = request.Cursor?.Balance ?? opening;
        foreach (var row in rows)
        {
            running += row.Debit - row.Credit;
            row.RunningBalance = running;
        }

        return new LedgerPage
        {
            AccountId = request.AccountId,
            AccountCode = account.Code,
            AccountName = account.NameAr,
            From = request.From,
            To = request.To,
            OpeningBalance = opening,
            PeriodDebit = totals.Debit,
            PeriodCredit = totals.Credit,
            Rows = rows,
            HasMore = hasMore,
            DraftEntries = drafts.Entries,
            DraftDebit = drafts.Debit,
            DraftCredit = drafts.Credit,
            NextCursor = rows.Count == 0
                ? null
                : new LedgerCursor
                {
                    EntryDate = rows[^1].EntryDate, LineId = rows[^1].LineId,
                    Balance = rows[^1].RunningBalance
                }.ToToken()
        };
    }

    private sealed class AccountHead
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public string Path { get; set; } = "/";
        public string NameAr { get; set; } = "";
    }

    private sealed class LedgerTotals
    {
        public decimal Debit { get; set; }
        public decimal Credit { get; set; }
    }
}
