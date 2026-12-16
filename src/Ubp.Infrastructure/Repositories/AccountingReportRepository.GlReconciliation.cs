using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class AccountingReportRepository
{
    /// <summary>
    /// فحص مطابقة دائم يعمل مع كل ميزان مراجعة: يقارن الأرصدة الشهرية
    /// المجمّعة (gl_balances، مجمّعة عبر مراكز التكلفة) بمجموع سطور
    /// القيود المرحّلة لكل فرع وشهر وحساب، حتى شهر تاريخ «إلى» وفي
    /// نطاق الفروع المعروض، ويرجع الاختلافات فقط (أول 50 للعرض مع
    /// العدد الإجمالي). فرع السطر وتاريخه من رأس القيد، نفس معنى
    /// شاشة قيود اليومية، فأي انحراف قديم أو كتابة خارج الترحيل
    /// الطبيعي يظهر تنبيهاً في الميزان بدل أن يمر بصمت.
    /// </summary>
    private static async Task<IReadOnlyList<GlBalanceMismatch>> GlMismatchesAsync(
        NpgsqlConnection connection, DateTime to, Guid[] branchIds, CancellationToken ct)
    {
        const string sql = """
            WITH aggregated AS (
                SELECT b.period_month, b.branch_id, b.account_id,
                       sum(b.debit) AS debit, sum(b.credit) AS credit
                FROM gl_balances b
                WHERE b.period_month <= date_trunc('month', @to::date)::date
                  AND (cardinality(@branchIds) = 0 OR b.branch_id = ANY(@branchIds))
                GROUP BY b.period_month, b.branch_id, b.account_id
            ), journal AS (
                SELECT date_trunc('month', e.entry_date)::date AS period_month,
                       e.branch_id, l.account_id,
                       sum(l.debit) AS debit, sum(l.credit) AS credit
                FROM journal_entry_lines l
                JOIN journal_entries e ON e.id = l.entry_id AND e.status = 'posted'
                WHERE l.is_posted
                  AND e.entry_date < (date_trunc('month', @to::date)
                                      + interval '1 month')::date
                  AND (cardinality(@branchIds) = 0 OR e.branch_id = ANY(@branchIds))
                GROUP BY 1, 2, 3
            ), diff AS (
                SELECT coalesce(a.period_month, j.period_month) AS period_month,
                       coalesce(a.branch_id, j.branch_id)       AS branch_id,
                       coalesce(a.account_id, j.account_id)     AS account_id,
                       coalesce(a.debit, 0)  AS aggregated_debit,
                       coalesce(a.credit, 0) AS aggregated_credit,
                       coalesce(j.debit, 0)  AS journal_debit,
                       coalesce(j.credit, 0) AS journal_credit
                FROM aggregated a
                FULL OUTER JOIN journal j
                  ON j.period_month = a.period_month
                 AND j.branch_id = a.branch_id
                 AND j.account_id = a.account_id
                WHERE coalesce(a.debit, 0)  <> coalesce(j.debit, 0)
                   OR coalesce(a.credit, 0) <> coalesce(j.credit, 0)
            )
            SELECT d.period_month AS PeriodMonth,
                   d.branch_id AS BranchId, br.name_ar AS BranchName,
                   d.account_id AS AccountId, ac.code AS AccountCode,
                   ac.name_ar AS AccountName,
                   d.aggregated_debit AS AggregatedDebit,
                   d.aggregated_credit AS AggregatedCredit,
                   d.journal_debit AS JournalDebit,
                   d.journal_credit AS JournalCredit,
                   (count(*) OVER ())::int AS TotalCount
            FROM diff d
            JOIN branches br ON br.id = d.branch_id
            JOIN accounts ac ON ac.id = d.account_id
            ORDER BY d.period_month, br.name_ar, ac.code
            LIMIT 50
            """;

        var rows = await connection.QueryAsync<GlBalanceMismatch>(new CommandDefinition(sql,
            new { to, branchIds }, cancellationToken: ct));
        return rows.ToList();
    }
}
