using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IAccountingReportRepository
{
    Task<TrialBalanceReport> TrialBalanceAsync(DateTime from, DateTime to, Guid[] branchIds,
        CancellationToken ct = default);
    Task<LedgerPage> LedgerAsync(LedgerRequest request, CancellationToken ct = default);
    Task<PartyStatementReport> PartyStatementAsync(char partyType, Guid partyId, DateTime from,
        DateTime to, Guid[] branchIds, CancellationToken ct = default);
    /// <summary>كشف حساب الجاري بين فرعين من مستندات التحويل المرحّلة — 0379.</summary>
    Task<BranchCurrentStatementReport> BranchCurrentStatementAsync(Guid branchId,
        Guid counterBranchId, DateTime from, DateTime to, CancellationToken ct = default);
    Task<IReadOnlyList<CostCenterAnalysisRow>> CostCenterAsync(DateTime from, DateTime to,
        Guid[] branchIds, CancellationToken ct = default);
    Task<IReadOnlyList<StockVsGlRow>> StockVsGlAsync(Guid[] branchIds, CancellationToken ct = default);
    /// <summary>الحسابات المرتبطة بمستندات مع تحليل فروق قيود المستندات مقابل الأستاذ — 0080.</summary>
    Task<IReadOnlyList<DocumentAccountRow>> DocumentAccountsAsync(Guid[] branchIds,
        DateTime from, DateTime to, CancellationToken ct = default);
    /// <summary>تفاصيل فرق حساب: القيود اليدوية خلال الفترة ومصادر أخرى — 0229.</summary>
    Task<ReconciliationDetail?> GetDocumentAccountDetailAsync(Guid accountId, Guid[] branchIds,
        DateTime from, DateTime to, CancellationToken ct = default);
}

public sealed partial class AccountingReportRepository : IAccountingReportRepository
{
    private readonly IDbConnectionFactory _factory;

    public AccountingReportRepository(IDbConnectionFactory factory) => _factory = factory;

    /// <summary>
    /// ميزان المراجعة بحدود اليوم تماماً كما في قيود اليومية: الرصيد
    /// الافتتاحي قبل تاريخ «من»، وحركة الفترة من «من» إلى «إلى» شاملة
    /// الطرفين، فلا يدخل باقي شهر «إلى» ولا أول شهر «من» في الحركة.
    /// الشهور الكاملة داخل الفترة (وقبلها للافتتاحي) تُقرأ من الأرصدة
    /// الشهرية المجمّعة للسرعة، وشهرا الطرف الجزئيان فقط يُحسبان من
    /// سطور القيود المرحّلة بتاريخ رأس القيد وفرعه — نفس معنى شاشة
    /// القيود. فحص المطابقة الدائم في
    /// <see cref="GlMismatchesAsync"/> ينبّه إن اختلفت المجمّعات عن
    /// السطور، لأن أرقام الشهور الكاملة تأتي منها.
    /// </summary>
    public async Task<TrialBalanceReport> TrialBalanceAsync(DateTime from, DateTime to, Guid[] branchIds,
        CancellationToken ct = default)
    {
        const string sql = """
            WITH bounds AS (
                SELECT @from::date AS from_date,
                       @to::date   AS to_date,
                       date_trunc('month', @from::date)::date AS month_from,
                       date_trunc('month', @to::date)::date   AS month_to,
                       (date_trunc('month', @from::date)
                           + interval '1 month' - interval '1 day')::date AS month_from_end,
                       (date_trunc('month', @to::date)
                           + interval '1 month' - interval '1 day')::date AS month_to_end
            ), calc AS (
                SELECT *,
                       CASE WHEN from_date = month_from THEN month_from
                            ELSE (month_from + interval '1 month')::date
                       END AS first_full_month,
                       CASE WHEN to_date = month_to_end THEN month_to
                            ELSE (month_to - interval '1 month')::date
                       END AS last_full_month
                FROM bounds
            ), parts AS (
                -- افتتاحي: الشهور الكاملة قبل شهر «من» من المجمّعات.
                SELECT b.account_id, sum(b.debit) AS opening_debit,
                       sum(b.credit) AS opening_credit,
                       0::numeric AS debit, 0::numeric AS credit
                FROM gl_balances b CROSS JOIN calc x
                WHERE b.period_month < x.month_from
                  AND (cardinality(@branchIds) = 0 OR b.branch_id = ANY(@branchIds))
                GROUP BY b.account_id
                UNION ALL
                -- افتتاحي: أيام شهر «من» قبل تاريخ «من» من السطور المرحّلة.
                SELECT l.account_id, sum(l.debit), sum(l.credit), 0, 0
                FROM journal_entry_lines l
                JOIN journal_entries e ON e.id = l.entry_id AND e.status = 'posted'
                CROSS JOIN calc x
                WHERE l.is_posted
                  AND e.entry_date >= x.month_from AND e.entry_date < x.from_date
                  AND (cardinality(@branchIds) = 0 OR e.branch_id = ANY(@branchIds))
                GROUP BY l.account_id
                UNION ALL
                -- حركة: باقي شهر «من» الجزئي من السطور المرحّلة.
                SELECT l.account_id, 0, 0, sum(l.debit), sum(l.credit)
                FROM journal_entry_lines l
                JOIN journal_entries e ON e.id = l.entry_id AND e.status = 'posted'
                CROSS JOIN calc x
                WHERE l.is_posted AND x.from_date > x.month_from
                  AND e.entry_date BETWEEN x.from_date
                                       AND least(x.month_from_end, x.to_date)
                  AND (cardinality(@branchIds) = 0 OR e.branch_id = ANY(@branchIds))
                GROUP BY l.account_id
                UNION ALL
                -- حركة: الشهور الكاملة داخل الفترة من المجمّعات.
                SELECT b.account_id, 0, 0, sum(b.debit), sum(b.credit)
                FROM gl_balances b CROSS JOIN calc x
                WHERE b.period_month BETWEEN x.first_full_month AND x.last_full_month
                  AND (cardinality(@branchIds) = 0 OR b.branch_id = ANY(@branchIds))
                GROUP BY b.account_id
                UNION ALL
                -- حركة: شهر «إلى» الجزئي من السطور المرحّلة (إن لم يكن
                -- هو نفسه شهر «من» الجزئي المحسوب أعلاه).
                SELECT l.account_id, 0, 0, sum(l.debit), sum(l.credit)
                FROM journal_entry_lines l
                JOIN journal_entries e ON e.id = l.entry_id AND e.status = 'posted'
                CROSS JOIN calc x
                WHERE l.is_posted AND x.to_date < x.month_to_end
                  AND (x.month_to > x.month_from OR x.from_date = x.month_from)
                  AND e.entry_date BETWEEN x.month_to AND x.to_date
                  AND (cardinality(@branchIds) = 0 OR e.branch_id = ANY(@branchIds))
                GROUP BY l.account_id
            ), bal AS (
                SELECT account_id,
                       sum(opening_debit)  AS opening_debit,
                       sum(opening_credit) AS opening_credit,
                       sum(debit)          AS debit,
                       sum(credit)         AS credit
                FROM parts GROUP BY account_id
            )
            SELECT a.id AS AccountId, a.code AS Code, a.name_ar AS NameAr, a.name_en AS NameEn,
                   a.account_type AS AccountType, a.level AS Level, a.is_active AS IsActive,
                   coalesce(bal.opening_debit, 0)  AS OpeningDebit,
                   coalesce(bal.opening_credit, 0) AS OpeningCredit,
                   coalesce(bal.debit, 0)  AS Debit,
                   coalesce(bal.credit, 0) AS Credit
            FROM accounts a LEFT JOIN bal ON bal.account_id = a.id
            -- الحساب المعطّل يُعرض أيضًا إن كان له رصيد؛ استثناؤه يخلّ بتوازن الميزان.
            WHERE NOT a.is_group
              AND (coalesce(bal.opening_debit, 0) <> 0 OR coalesce(bal.opening_credit, 0) <> 0
                   OR coalesce(bal.debit, 0) <> 0 OR coalesce(bal.credit, 0) <> 0)
            ORDER BY a.code
            """;

        const string draftsSql = """
            SELECT count(*) AS Entries,
                   coalesce(sum(e.total_debit), 0) AS Debit,
                   coalesce(sum(e.total_credit), 0) AS Credit
            FROM journal_entries e
            WHERE e.status = 'draft'
              AND e.entry_date <= @to::date
              AND (cardinality(@branchIds) = 0 OR e.branch_id = ANY(@branchIds))
            """;

        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<TrialBalanceRow>(new CommandDefinition(sql,
            new { from, to, branchIds }, cancellationToken: ct));
        var drafts = await connection.QuerySingleAsync<(int Entries, decimal Debit, decimal Credit)>(
            new CommandDefinition(draftsSql, new { to, branchIds }, cancellationToken: ct));
        var mismatches = await GlMismatchesAsync(connection, to, branchIds, ct);
        return new TrialBalanceReport
        {
            From = from, To = to, BranchIds = branchIds, Rows = rows.ToList(),
            DraftEntries = drafts.Entries, DraftDebit = drafts.Debit, DraftCredit = drafts.Credit,
            GlMismatches = mismatches,
            GlMismatchCount = mismatches.Count == 0 ? 0 : mismatches[0].TotalCount
        };
    }
}
