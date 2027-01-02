using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public partial interface ITreasuryRepository
{
    /// <summary>مطابقة أرصدة الخزائن (رصيد الشفت مقابل الأستاذ) خلال فترة.</summary>
    Task<IReadOnlyList<ShiftGlReconciliationRow>> ListShiftGlReconciliationAsync(Guid? branchId,
        DateTime? from = null, DateTime? to = null, CancellationToken ct = default);

    /// <summary>تحليل الفرق **خلال الفترة**: شفتات الفترة + قيود الأستاذ داخل الفترة.</summary>
    Task<ShiftGlReconciliationDetail?> GetShiftGlReconciliationDetailAsync(Guid treasuryId,
        Guid? branchId, DateTime? from = null, DateTime? to = null,
        CancellationToken ct = default);
}

/// <summary>
/// مطابقة رصيد الخزينة في الشفت مع رصيد حسابها في الأستاذ خلال **فترة الفلتر**:
/// فرق أول المدة (قبل أول شفت في الفترة) + حركة الشفتات غير المُرحّلة + فروق العدّ
/// − قيود الأستاذ داخل الفترة التي لا تخص نافذة شفت — 0228/0230.
/// مصدر فرع القيد وتاريخه هو **رأس القيد** وحده (كما في حارس الخزينة): فرع السطر
/// وتاريخه نسخة منه مفروضة بقاعدة البيانات (0306)، فلا يختلف رقم المطابقة عن المتاح.
/// </summary>
public sealed partial class TreasuryRepository
{
    private sealed record ShiftScope(Guid Id, string Code, DateTime OpenedAt, DateTime? ClosedAt,
        decimal Opening, decimal? Counted, decimal? Expected, decimal Variance);

    public async Task<IReadOnlyList<ShiftGlReconciliationRow>> ListShiftGlReconciliationAsync(
        Guid? branchId, DateTime? from = null, DateTime? to = null,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await ListShiftGlReconciliationAsync(connection, branchId, from, to, ct);
    }

    private static async Task<IReadOnlyList<ShiftGlReconciliationRow>> ListShiftGlReconciliationAsync(
        NpgsqlConnection connection, Guid? branchId, DateTime? from, DateTime? to,
        CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<ShiftGlReconciliationRow>(new CommandDefinition("""
            SELECT t.id AS TreasuryId, t.code AS Code, t.name_ar AS NameAr,
                   t.treasury_type AS TreasuryType,
                   t.account_id AS AccountId, a.code AS AccountCode, a.name_ar AS AccountName,
                   COALESCE(lc.branch_id, t.branch_id) AS BranchId,
                   lc.shift_id AS ShiftId, lc.shift_code AS ShiftCode,
                   lc.shift_status AS ShiftStatus, lc.opened_at AS OpenedAt,
                   lc.closed_at AS ClosedAt,
                   COALESCE(lc.opening_cash, 0) AS OpeningCash,
                   COALESCE(lc.expected_cash, 0) AS ExpectedCash,
                   lc.counted_cash AS CountedCash,
                   COALESCE(lc.variance, 0) AS Variance,
                   ROUND(COALESCE(lc.counted_cash, lc.expected_cash, 0), 2) AS ShiftBalance,
                   ROUND(COALESCE(gl.balance, 0), 2) AS GlBalance
            FROM treasuries t
            JOIN accounts a ON a.id = t.account_id
            -- آخر شفت **داخل الفترة** إن وُجد، وإلا آخر شفت حتى نهاية الفترة.
            LEFT JOIN LATERAL (
                SELECT c.shift_id, s.code AS shift_code, s.status AS shift_status,
                       s.opened_at, s.closed_at, s.branch_id,
                       c.opening_cash, c.expected_cash, c.counted_cash, c.variance
                FROM shift_cash_counts c
                JOIN cashier_shifts s ON s.id = c.shift_id
                WHERE c.treasury_id = t.id
                  AND (@branchId::uuid IS NULL OR s.branch_id = @branchId::uuid)
                  AND (@to::date IS NULL OR s.opened_at::date <= @to::date)
                ORDER BY (@from::date IS NOT NULL AND s.opened_at::date >= @from::date) DESC,
                         s.opened_at DESC
                LIMIT 1
            ) lc ON true
            -- رصيد الأستاذ (مرحّل فقط) **حتى نهاية الفترة** — لا يتأثر بحركات ما بعدها.
            LEFT JOIN LATERAL (
                SELECT COALESCE(SUM(l.debit - l.credit), 0) AS balance
                FROM journal_entry_lines l
                JOIN journal_entries e ON e.id = l.entry_id
                WHERE e.status = 'posted' AND l.account_id = t.account_id
                  AND (@to::date IS NULL OR e.entry_date <= @to::date)
                  AND e.branch_id = CASE WHEN t.is_company_wide
                                          OR EXISTS (SELECT 1 FROM treasury_branches tb
                                                     WHERE tb.treasury_id = t.id
                                                       AND tb.branch_id = COALESCE(lc.branch_id,
                                                           @branchId::uuid))
                                          THEN COALESCE(lc.branch_id, t.branch_id)
                                          ELSE t.branch_id END
            ) gl ON true
            WHERE t.is_active AND NOT t.payroll_only
              AND (@branchId::uuid IS NULL OR t.is_company_wide
                   OR t.branch_id = @branchId::uuid
                   OR EXISTS (SELECT 1 FROM treasury_branches tb
                              WHERE tb.treasury_id = t.id
                                AND tb.branch_id = @branchId::uuid))
              AND (t.follow_in_shift OR lc.shift_id IS NOT NULL)
            ORDER BY t.code
            """, new { branchId, from = from?.Date, to = to?.Date }, cancellationToken: ct))).ToList();

        // الشفت المفتوح: يُعاد حساب «المتوقع» من المستندات (نفس منطق تقرير الشفت).
        foreach (var row in rows.Where(r => r.ShiftStatus == ShiftStatuses.Open && r.ShiftId is not null))
        {
            var movement = await TreasuryMovementAsync(connection, null, row.TreasuryId,
                row.BranchId, row.ShiftId!.Value, row.OpenedAt!.Value, row.ClosedAt, ct,
                countExpenseDocuments: true);
            row.ExpectedCash = Math.Round(row.OpeningCash + movement, 2,
                MidpointRounding.AwayFromZero);
            row.ShiftBalance = row.CountedCash ?? row.ExpectedCash;
            row.Variance = row.CountedCash is { } counted
                ? Math.Round(counted - row.ExpectedCash, 2, MidpointRounding.AwayFromZero)
                : 0m;
        }

        return rows;
    }

    public async Task<ShiftGlReconciliationDetail?> GetShiftGlReconciliationDetailAsync(
        Guid treasuryId, Guid? branchId, DateTime? from = null, DateTime? to = null,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await ListShiftGlReconciliationAsync(connection, branchId, from, to, ct);
        var row = rows.FirstOrDefault(r => r.TreasuryId == treasuryId);
        if (row is null) return null;

        var detail = new ShiftGlReconciliationDetail { Row = row };
        var toDate = (to ?? DateTime.Today).Date;
        var fromDate = (from ?? toDate).Date;

        // شفتات الفترة التي ظهرت فيها هذه الخزينة.
        var shifts = (await connection.QueryAsync<ShiftScope>(new CommandDefinition("""
            SELECT s.id AS Id, s.code AS Code, s.opened_at AS OpenedAt, s.closed_at AS ClosedAt,
                   COALESCE(c.opening_cash, 0) AS Opening,
                   c.counted_cash AS Counted, c.expected_cash AS Expected,
                   COALESCE(c.variance, 0) AS Variance
            FROM cashier_shifts s
            JOIN shift_cash_counts c ON c.shift_id = s.id AND c.treasury_id = @treasuryId
            WHERE (@branchId::uuid IS NULL OR s.branch_id = @branchId::uuid)
              AND s.opened_at::date <= @to
              AND (s.closed_at IS NULL OR s.closed_at::date >= @from)
            ORDER BY s.opened_at
            """, new { treasuryId, branchId, from = fromDate, to = toDate },
            cancellationToken: ct))).ToList();

        var items = new List<ShiftGlReconciliationItem>();
        if (shifts.Count == 0)
        {
            detail.Items = items;
            return detail;
        }

        static decimal R(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
        var firstDay = shifts[0].OpenedAt.Date;
        var glBefore = await GlNetAsync(connection, row.AccountId, row.BranchId, null,
            firstDay.AddDays(-1), ct);
        var glPeriod = await GlNetAsync(connection, row.AccountId, row.BranchId, firstDay, toDate,
            ct);

        decimal movement = 0m, postedInShift = 0m, countVariance = 0m;
        foreach (var shift in shifts)
        {
            var shiftMovement = await TreasuryMovementAsync(connection, null, row.TreasuryId,
                row.BranchId, shift.Id, new DateTimeOffset(shift.OpenedAt),
                shift.ClosedAt is { } closed ? new DateTimeOffset(closed) : null, ct,
                countExpenseDocuments: true);
            movement += shiftMovement;
            postedInShift += await ShiftPostingsAsync(connection, row.AccountId, row.BranchId,
                shift.Id, shift.OpenedAt, shift.ClosedAt, firstDay, toDate, ct);
            countVariance += shift.Variance;
        }

        detail.GlBeforeOpen = R(glBefore);
        detail.OpeningGap = R(shifts[0].Opening - glBefore);
        detail.Movement = R(movement);
        detail.PostedInShift = R(postedInShift);
        detail.UnpostedMovement = R(movement - postedInShift);
        detail.CountVariance = R(countVariance);
        // قيود الأستاذ **داخل الفترة** التي لا تخص نافذة أي شفت (سندات/قيود خارج الشفتات).
        detail.PostedAfterShift = R(-(glPeriod - postedInShift));

        if (detail.OpeningGap != 0)
            items.Add(new ShiftGlReconciliationItem
            { Kind = "opening_gap", DocDate = firstDay, Amount = detail.OpeningGap });
        foreach (var shift in shifts.Where(s => s.Variance != 0))
            items.Add(new ShiftGlReconciliationItem
            {
                Kind = "count_variance", DocNo = shift.Code,
                DocDate = (shift.ClosedAt ?? shift.OpenedAt).Date, Amount = R(shift.Variance)
            });

        // كل قيد داخل الفترة على حساب الخزينة لا يخص نافذة أي شفت — سطر ببياناته.
        var periodEntries = (await connection.QueryAsync<(string? DocNo, DateTime DocDate,
            string Description, Guid? ShiftId, DateTime CreatedAt, decimal Net)>(
            new CommandDefinition("""
            SELECT e.reference AS DocNo, e.entry_date::timestamp AS DocDate,
                   COALESCE(e.description, e.source_type) AS Description,
                   e.shift_id AS ShiftId, e.created_at::timestamp AS CreatedAt,
                   ROUND(SUM(l.debit - l.credit), 2) AS Net
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.status = 'posted' AND l.account_id = @accountId AND e.branch_id = @branchId
              AND e.entry_date BETWEEN @from AND @to
            GROUP BY e.id, e.reference, e.entry_date, e.description, e.source_type,
                     e.shift_id, e.created_at
            ORDER BY e.entry_date
            """, new
        {
            accountId = row.AccountId, branchId = row.BranchId, from = firstDay, to = toDate
        }, cancellationToken: ct))).ToList();

        bool OwnedByShift(Guid? shiftId, DateTime createdAt) =>
            shifts.Any(s => s.Id == shiftId ||
                            (createdAt >= s.OpenedAt &&
                             (s.ClosedAt is null || createdAt <= s.ClosedAt)));

        items.AddRange(periodEntries
            .Where(e => !OwnedByShift(e.ShiftId, e.CreatedAt))
            .Select(e => new ShiftGlReconciliationItem
            {
                Kind = "posted_in_period_outside_shift", DocNo = e.DocNo,
                DocDate = e.DocDate.Date, Status = "posted", Description = e.Description,
                Amount = R(-e.Net)
            }));

        detail.Items = items;
        return detail;
    }

    /// <summary>صافي قيود الأستاذ المُرحّلة على حساب خزينة في مدى تواريخ (أو قبل تاريخ).</summary>
    private static async Task<decimal> GlNetAsync(NpgsqlConnection connection, Guid accountId,
        Guid branchId, DateTime? from, DateTime to, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(l.debit - l.credit), 0)
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.status = 'posted' AND l.account_id = @accountId AND e.branch_id = @branchId
              AND (@from::date IS NULL OR e.entry_date >= @from::date)
              AND e.entry_date <= @to::date
            """, new { accountId, branchId, from = from?.Date, to = to.Date },
            cancellationToken: ct));

    /// <summary>
    /// الجزء المُرحّل من حركة شفت: قيوده المربوطة به أو ما أُنشئ داخل نافذته،
    /// بشرط أن يقع **تاريخ القيد** داخل فترة المطابقة نفسها (أساس GlNetAsync):
    /// قيد أُنشئ في الشفت بتاريخ خارج الفترة يظهر في أول المدة أو بعد الفترة،
    /// فتبقى بنود «قيود الفترة خارج الشفت» مساوية لمكوّنها بالضبط.
    /// </summary>
    private static async Task<decimal> ShiftPostingsAsync(NpgsqlConnection connection,
        Guid accountId, Guid branchId, Guid shiftId, DateTime openedAt, DateTime? closedAt,
        DateTime from, DateTime to, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(l.debit - l.credit), 0)
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.status = 'posted' AND l.account_id = @accountId AND e.branch_id = @branchId
              AND e.entry_date BETWEEN @from AND @to
              AND (e.shift_id = @shiftId
                   OR (e.created_at >= @openedAt
                       AND (@closedAt::timestamptz IS NULL OR e.created_at <= @closedAt)))
            """, new { accountId, branchId, shiftId, openedAt, closedAt,
                from = from.Date, to = to.Date },
            cancellationToken: ct));
}
