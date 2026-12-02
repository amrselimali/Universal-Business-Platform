using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public partial interface ITreasuryRepository
{
    /// <summary>مطابقة أرصدة الخزائن: رصيد الشفت (معدود/متوقع) مقابل رصيد الأستاذ.</summary>
    Task<IReadOnlyList<ShiftGlReconciliationRow>> ListShiftGlReconciliationAsync(Guid? branchId,
        DateTime? to = null, CancellationToken ct = default);

    /// <summary>تحليل الفرق لخزينة ومصادره (مسودات/سندات بلا قيد/مصروفات مسودة/قيود لاحقة).</summary>
    Task<ShiftGlReconciliationDetail?> GetShiftGlReconciliationDetailAsync(Guid treasuryId,
        Guid? branchId, DateTime? to = null, CancellationToken ct = default);
}

/// <summary>
/// مطابقة رصيد كل خزينة كما يظهر في الشفت (النقد المعدود أو المتوقع) مع رصيد حسابها
/// في الأستاذ (القيود المرحّلة)، وتفكيك الفرق إلى: فرق أول المدة + حركة الشفت غير المرحّلة
/// + فرق العدّ − القيود المرحّلة بعد الشفت، مع تفصيل المستندات المسبِّبة — 0228.
/// </summary>
public sealed partial class TreasuryRepository
{
    public async Task<IReadOnlyList<ShiftGlReconciliationRow>> ListShiftGlReconciliationAsync(
        Guid? branchId, DateTime? to = null, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await ListShiftGlReconciliationAsync(connection, branchId, to, ct);
    }

    private static async Task<IReadOnlyList<ShiftGlReconciliationRow>> ListShiftGlReconciliationAsync(
        NpgsqlConnection connection, Guid? branchId, DateTime? to, CancellationToken ct)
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
            -- آخر شفت ظهرت فيه الخزينة (نافذة العدّ والحركة).
            LEFT JOIN LATERAL (
                SELECT c.shift_id, s.code AS shift_code, s.status AS shift_status,
                       s.opened_at, s.closed_at, s.branch_id,
                       c.opening_cash, c.expected_cash, c.counted_cash, c.variance
                FROM shift_cash_counts c
                JOIN cashier_shifts s ON s.id = c.shift_id
                WHERE c.treasury_id = t.id
                  AND (@branchId::uuid IS NULL OR s.branch_id = @branchId::uuid)
                  AND (@to::date IS NULL OR s.opened_at::date <= @to::date)
                ORDER BY s.opened_at DESC
                LIMIT 1
            ) lc ON true
            -- رصيد الأستاذ (مرحّل فقط): الخزينة العامة على فرع الشفت، والخاصة على فرعها.
            LEFT JOIN LATERAL (
                SELECT COALESCE(SUM(l.debit - l.credit), 0) AS balance
                FROM journal_entry_lines l
                JOIN journal_entries e ON e.id = l.entry_id
                WHERE e.status = 'posted' AND l.account_id = t.account_id
                  AND l.branch_id = CASE WHEN t.is_company_wide
                                          THEN COALESCE(lc.branch_id, t.branch_id)
                                          ELSE t.branch_id END
            ) gl ON true
            WHERE t.is_active
              AND (@branchId::uuid IS NULL OR t.is_company_wide
                   OR t.branch_id = @branchId::uuid)
              AND (t.follow_in_shift OR lc.shift_id IS NOT NULL)
            ORDER BY t.code
            """, new { branchId, to = to?.Date }, cancellationToken: ct))).ToList();

        // الشفت المفتوح: يُعاد حساب «المتوقع» من المستندات (نفس منطق تقرير الشفت) لأن
        // القيمة المحفوظة قد تكون قديمة بعد أي إضافة/تعديل — والمغلق سجل تاريخي.
        foreach (var row in rows.Where(r => r.ShiftStatus == ShiftStatuses.Open && r.ShiftId is not null))
        {
            var movement = await TreasuryMovementAsync(connection, null, row.TreasuryId,
                row.BranchId, row.ShiftId!.Value, row.OpenedAt!.Value, row.ClosedAt, ct,
                countExpenseDocuments: true);
            row.ExpectedCash = Math.Round(row.OpeningCash + movement, 2,
                MidpointRounding.AwayFromZero);
            // «رصيد الخزينة في الشفت» كما تعرضه شاشة الشفتات: المعدود إن سُجِّل وإلا المتوقع.
            row.ShiftBalance = row.CountedCash ?? row.ExpectedCash;
            row.Variance = row.CountedCash is { } counted
                ? Math.Round(counted - row.ExpectedCash, 2, MidpointRounding.AwayFromZero)
                : 0m;
        }

        return rows;
    }

    public async Task<ShiftGlReconciliationDetail?> GetShiftGlReconciliationDetailAsync(
        Guid treasuryId, Guid? branchId, DateTime? to = null, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await ListShiftGlReconciliationAsync(connection, branchId, to, ct);
        var row = rows.FirstOrDefault(r => r.TreasuryId == treasuryId);
        if (row is null) return null;

        var detail = new ShiftGlReconciliationDetail { Row = row };
        if (row.ShiftId is not { } shiftId) return detail;

        // طرف الأستاذ موزَّعًا على أزمنة الشفت: قبل الفتح / داخله (أو مربوط بالشفت) / بعده.
        // التوزيع بزمن **إنشاء القيد** + رابط الشفت — لا بزمن الترحيل — حتى تبقى قيود الشفت
        // التي تُرحَّل عند الاعتماد محسوبة «داخل الشفت» (وإلا ظهرت كقيود لاحقة) — 0228.
        var gl = await connection.QuerySingleAsync<(decimal BeforeOpen, decimal InShift,
            decimal AfterShift)>(new CommandDefinition("""
            SELECT
                COALESCE(SUM(l.debit - l.credit) FILTER (
                    WHERE e.created_at < @openedAt
                      AND (e.shift_id IS NULL OR e.shift_id <> @shiftId)), 0) AS BeforeOpen,
                COALESCE(SUM(l.debit - l.credit) FILTER (
                    WHERE e.shift_id = @shiftId
                       OR (e.created_at >= @openedAt
                           AND (@closedAt::timestamptz IS NULL
                                OR e.created_at <= @closedAt))), 0) AS InShift,
                COALESCE(SUM(l.debit - l.credit) FILTER (
                    WHERE @closedAt::timestamptz IS NOT NULL
                      AND e.created_at > @closedAt
                      AND (e.shift_id IS NULL OR e.shift_id <> @shiftId)), 0) AS AfterShift
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.status = 'posted' AND l.account_id = @accountId
              AND l.branch_id = @glBranch
            """, new
        {
            accountId = row.AccountId, glBranch = row.BranchId, shiftId,
            openedAt = row.OpenedAt, closedAt = row.ClosedAt
        }, cancellationToken: ct));

        var movement = await TreasuryMovementAsync(connection, null, row.TreasuryId,
            row.BranchId, shiftId, row.OpenedAt!.Value, row.ClosedAt, ct,
            countExpenseDocuments: true);

        static decimal R(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

        detail.GlBeforeOpen = R(gl.BeforeOpen);
        detail.OpeningGap = R(row.OpeningCash - gl.BeforeOpen);
        detail.Movement = R(movement);
        detail.PostedInShift = R(gl.InShift);
        detail.UnpostedMovement = R(movement - gl.InShift);
        detail.PostedAfterShift = R(-gl.AfterShift);
        detail.CountVariance = row.CountedCash is { } counted ? R(counted - row.ExpectedCash) : 0m;

        var items = new List<ShiftGlReconciliationItem>();
        if (detail.OpeningGap != 0)
            items.Add(new ShiftGlReconciliationItem
            {
                Kind = "opening_gap", DocDate = row.OpenedAt?.LocalDateTime.Date,
                Amount = detail.OpeningGap
            });
        if (detail.CountVariance != 0)
            items.Add(new ShiftGlReconciliationItem
            {
                Kind = "count_variance", DocNo = row.ShiftCode,
                DocDate = row.ClosedAt?.LocalDateTime.Date, Amount = detail.CountVariance
            });

        // (١) قيود مسودة على حساب الخزينة داخل نافذة الشفت — ترفع الفرق (غير موجودة بالأستاذ).
        var draftEntries = await connection.QueryAsync<(string? DocNo, DateTime DocDate,
            string Description, decimal Amount)>(new CommandDefinition("""
            SELECT e.reference AS DocNo, e.entry_date AS DocDate,
                   COALESCE(e.description, e.source_type) AS Description,
                   ROUND(SUM(l.debit - l.credit), 2) AS Amount
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.status = 'draft' AND l.account_id = @accountId AND l.branch_id = @glBranch
              AND (e.shift_id = @shiftId
                   OR (e.created_at >= @openedAt
                       AND (@closedAt::timestamptz IS NULL OR e.created_at <= @closedAt)))
            GROUP BY e.id, e.reference, e.entry_date, e.description, e.source_type, e.created_at
            ORDER BY e.entry_date, e.created_at
            """, new
        {
            accountId = row.AccountId, glBranch = row.BranchId, shiftId,
            openedAt = row.OpenedAt, closedAt = row.ClosedAt
        }, cancellationToken: ct));
        items.AddRange(draftEntries.Select(x => new ShiftGlReconciliationItem
        {
            Kind = "draft_entry", DocNo = x.DocNo, DocDate = x.DocDate.Date,
            Status = "draft", Description = x.Description, Amount = R(x.Amount)
        }));

        // (٢) سندات/مستندات لها حركة نقدية ولم يُنشأ لها قيد بعد (بلا سند مصروف تشغيلي).
        var vouchers = await connection.QueryAsync<(string? DocNo, DateTime DocDate, string Status,
            decimal Amount)>(new CommandDefinition("""
            SELECT v.doc_no AS DocNo, v.doc_date AS DocDate, v.status AS Status,
                   ROUND(CASE
                     WHEN v.treasury_id = @treasuryId AND v.voucher_type = 'receipt'
                          AND EXISTS (SELECT 1 FROM customer_account_settlements bs
                                      WHERE bs.voucher_id = v.id) THEN v.total_amount
                     WHEN v.treasury_id = @treasuryId AND v.voucher_type = 'receipt'
                       THEN v.total_amount - v.provider_fee_total
                     WHEN v.treasury_id = @treasuryId AND v.voucher_type = 'payment'
                       THEN -v.total_amount
                     WHEN v.treasury_id = @treasuryId AND v.voucher_type = 'transfer'
                       THEN -(v.total_amount + v.fee_total)
                     WHEN v.to_treasury_id = @treasuryId AND v.voucher_type = 'transfer'
                       THEN v.total_amount
                     ELSE 0 END, 2) AS Amount
            FROM vouchers v
            WHERE v.branch_id = @glBranch AND v.status <> 'cancelled'
              AND (v.treasury_id = @treasuryId OR v.to_treasury_id = @treasuryId)
              AND v.created_at >= @openedAt
              AND (@closedAt::timestamptz IS NULL OR v.created_at <= @closedAt)
              AND NOT EXISTS (SELECT 1 FROM journal_entries e
                              WHERE e.source_type = 'voucher' AND e.source_id = v.id)
              AND NOT EXISTS (SELECT 1 FROM operating_expenses o WHERE o.voucher_id = v.id)
            ORDER BY v.created_at
            """, new
        {
            treasuryId = row.TreasuryId, glBranch = row.BranchId,
            openedAt = row.OpenedAt, closedAt = row.ClosedAt
        }, cancellationToken: ct));
        items.AddRange(vouchers.Select(x => new ShiftGlReconciliationItem
        {
            Kind = "voucher_no_entry", DocNo = x.DocNo, DocDate = x.DocDate.Date,
            Status = x.Status, Amount = R(x.Amount)
        }));

        // (٣) مصروفات تشغيلية مسودة بلا سند صرف (خصم من النقد بلا قيد).
        var expenses = await connection.QueryAsync<(string DocNo, DateTime DocDate, string? Notes,
            decimal Amount)>(new CommandDefinition("""
            SELECT COALESCE(o.doc_no, 'EXP-' || left(replace(o.id::text, '-', ''), 8)) AS DocNo,
                   o.doc_date AS DocDate, o.notes AS Notes, -ROUND(o.total_amount, 2) AS Amount
            FROM operating_expenses o
            WHERE o.treasury_id = @treasuryId AND o.branch_id = @glBranch
              AND o.status = 'DRAFT' AND o.voucher_id IS NULL
              AND o.created_at >= @openedAt
              AND (@closedAt::timestamptz IS NULL OR o.created_at <= @closedAt)
            ORDER BY o.created_at
            """, new
        {
            treasuryId = row.TreasuryId, glBranch = row.BranchId,
            openedAt = row.OpenedAt, closedAt = row.ClosedAt
        }, cancellationToken: ct));
        items.AddRange(expenses.Select(x => new ShiftGlReconciliationItem
        {
            Kind = "draft_expense", DocNo = x.DocNo, DocDate = x.DocDate.Date,
            Status = "DRAFT", Description = x.Notes, Amount = R(x.Amount)
        }));

        // (٤) قيود خارج نافذة الشفت على حساب الخزينة (أُنشئت بعده وغير مربوطة به) — موجودة
        // بالأستاذ وغير محسوبة بالشفت.
        var after = await connection.QueryAsync<(string? DocNo, DateTime DocDate,
            string Description, decimal Amount)>(new CommandDefinition("""
            SELECT e.reference AS DocNo, e.entry_date AS DocDate,
                   COALESCE(e.description, e.source_type) AS Description,
                   ROUND(SUM(l.debit - l.credit), 2) AS Amount
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.status = 'posted' AND l.account_id = @accountId AND l.branch_id = @glBranch
              AND @closedAt::timestamptz IS NOT NULL AND e.created_at > @closedAt
              AND (e.shift_id IS NULL OR e.shift_id <> @shiftId)
            GROUP BY e.id, e.reference, e.entry_date, e.description, e.source_type, e.created_at
            ORDER BY e.created_at
            """, new
        {
            accountId = row.AccountId, glBranch = row.BranchId, shiftId, closedAt = row.ClosedAt
        }, cancellationToken: ct));
        items.AddRange(after.Select(x => new ShiftGlReconciliationItem
        {
            Kind = "posted_after", DocNo = x.DocNo, DocDate = x.DocDate.Date,
            Status = "posted", Description = x.Description, Amount = R(-x.Amount)
        }));

        detail.Items = items;
        return detail;
    }
}
