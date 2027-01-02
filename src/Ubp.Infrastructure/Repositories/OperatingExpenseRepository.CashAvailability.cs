using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تفصيل فحص النقدية المتاحة: نفس معادلة حارس الخزينة بالحرف، لا حساب
/// موازٍ — الحارس نفسه يقرأ <see cref="TreasuryCashAvailability.Available"/>
/// من هذا التفصيل، وزر «فحص النقدية المتاحة» يعرض سطوره، فالرقم
/// المعروض هو رقم الحارس ومجموع السطور يساويه.
/// </summary>
public sealed partial class OperatingExpenseRepository
{
    /// <summary>
    /// متاح خزينة داخل فرع واحد مفصّلاً: داخل شفت الفرع المفتوح إن وُجد،
    /// وإلا بمعادلة بلا شفت — نفس اختيار الحارس وعزل الفرع والمسودات
    /// الحاجزة بلا حد عمر.
    /// </summary>
    internal static async Task<TreasuryCashAvailability> CashAvailableBreakdownAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid treasuryId, Guid branchId,
        Guid? excludeExpenseId, CancellationToken ct) =>
        await OpenShiftCashBreakdownAsync(connection, tx, treasuryId, branchId,
            excludeExpenseId, ct)
        ?? await NoShiftCashBreakdownAsync(connection, tx, treasuryId, branchId,
            excludeExpenseId, ct);

    /// <summary>
    /// مكوّنات المتاح بلا شفت مفتوح: إن وُجد عدّ مقفول سابق للخزينة
    /// والفرع فالمتاح آخر معدود + الحركة المسجلة بعد إغلاقه − مسودات
    /// مصروفات ما بعد العدّ، بنفس منطق أول مدة الشفت المفتوح — فلا
    /// ينهار المتاح بين الإغلاق والفتح التالي ولا تحجز مسودة محسومة
    /// في العدّ ثانية. وبلا عدّ سابق تبقى معادلة الأستاذ الأصلية.
    /// </summary>
    private static async Task<TreasuryCashAvailability> NoShiftCashBreakdownAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid treasuryId, Guid branchId,
        Guid? excludeExpenseId, CancellationToken ct)
    {
        await LockTreasuryRowAsync(connection, tx, treasuryId, ct);
        var prev = await connection.QuerySingleOrDefaultAsync<(decimal CountedCash,
            DateTimeOffset ClosedAt, string ShiftCode)>(new CommandDefinition("""
            SELECT c.counted_cash AS CountedCash, p.closed_at AS ClosedAt,
                   p.code AS ShiftCode
            FROM shift_cash_counts c
            JOIN cashier_shifts p ON p.id = c.shift_id
            WHERE c.treasury_id = @treasuryId AND p.branch_id = @branchId
              AND p.status = 'closed' AND c.counted_cash IS NOT NULL
              AND p.closed_at IS NOT NULL
            ORDER BY p.closed_at DESC LIMIT 1
            """, new { treasuryId, branchId }, tx, cancellationToken: ct));
        if (prev.ClosedAt != default)
        {
            // مسودة أُنشئت حتى إغلاق شفت العدّ محسومة في المعدود نفسه
            // (قاعدة TreasuryGuard في الشفت المفتوح)، فالحاجز وحده ما
            // أُنشئ بعد العدّ وبلا ربط بشفت.
            var draftExpenses = await connection.ExecuteScalarAsync<decimal>(
                new CommandDefinition("""
                SELECT COALESCE(SUM(o.total_amount), 0) FROM operating_expenses o
                WHERE o.treasury_id = @treasuryId AND o.branch_id = @branchId
                  AND o.status = 'DRAFT' AND o.shift_id IS NULL
                  AND o.created_at > @closedAt
                  AND (@excludeId::uuid IS NULL OR o.id <> @excludeId::uuid)
                """, new { treasuryId, branchId, closedAt = prev.ClosedAt,
                    excludeId = excludeExpenseId }, tx, cancellationToken: ct));
            var countedLines = new List<CashAvailabilityLine>
            {
                new()
                {
                    LabelKey = "treasury.cash_check.opening_counted",
                    Amount = prev.CountedCash, IsOpening = true
                },
                new()
                {
                    LabelKey = "treasury.cash_check.after_count_movement",
                    Amount = await RecordedMovementAsync(connection, tx,
                        treasuryId, branchId, prev.ClosedAt, null, true, ct,
                        afterCount: true)
                },
                new()
                {
                    LabelKey = "treasury.cash_check.draft_expenses",
                    Amount = -draftExpenses
                }
            };
            return new TreasuryCashAvailability
            {
                TreasuryId = treasuryId, HasOpenShift = false,
                Lines = countedLines,
                Available = Math.Round(countedLines.Sum(l => l.Amount), 2,
                    MidpointRounding.AwayFromZero),
                LastCountedCash = prev.CountedCash,
                LastCountedAt = prev.ClosedAt,
                LastCountedShiftCode = prev.ShiftCode ?? ""
            };
        }
        var parts = await connection.QuerySingleAsync<(decimal Ledger, decimal DraftJournal,
            decimal Vouchers, decimal DraftExpenses, bool SharedAccount,
            bool HasPrevCount)>(new CommandDefinition("""
            SELECT
                -- رصيد الأستاذ المرحّل بنفس الرقم: الشهور الكاملة قبل الشهر
                -- الحالي من المجمّعات الشهرية، وأيام الشهر الحالي من السطور
                -- (0347) بدل جمع تاريخ الحساب كله في كل فحص.
                COALESCE((SELECT SUM(g.debit - g.credit)
                          FROM gl_balances g
                          WHERE g.account_id = t.account_id
                            AND g.branch_id = @branchId
                            AND g.period_month
                                < date_trunc('month', @today::date)::date), 0)
                + COALESCE((SELECT SUM(l.debit - l.credit)
                          FROM journal_entry_lines l
                          JOIN journal_entries e ON e.id = l.entry_id
                          WHERE e.status = 'posted' AND l.account_id = t.account_id
                            AND e.branch_id = @branchId
                            AND e.entry_date
                                >= date_trunc('month', @today::date)::date
                            AND e.entry_date <= @today::date), 0) AS Ledger,
                COALESCE((SELECT SUM(l.debit - l.credit)
                            FROM journal_entry_lines l
                            JOIN journal_entries e ON e.id = l.entry_id
                            WHERE e.status = 'draft' AND l.account_id = t.account_id
                              AND e.branch_id = @branchId
                              AND e.entry_date <= @today::date
                              AND (@excludeId::uuid IS NULL
                                   OR e.source_type <> 'operating_expense'
                                   OR e.source_id IS DISTINCT FROM @excludeId::uuid)), 0)
                    AS DraftJournal,
                COALESCE((SELECT SUM(CASE
                            WHEN v.voucher_type = 'receipt'
                                THEN v.total_amount - v.provider_fee_total
                            WHEN v.voucher_type = 'payment' THEN -v.total_amount
                            WHEN v.voucher_type = 'transfer' AND v.treasury_id = t.id
                                THEN -(v.total_amount + v.fee_total)
                            WHEN v.voucher_type = 'transfer' AND v.to_treasury_id = t.id
                                THEN v.total_amount
                            ELSE 0 END)
                      FROM vouchers v
                      WHERE v.journal_entry_id IS NULL AND v.status IN ('draft', 'posted')
                        -- سند فائت مربوط بشفت مغلق تحت المراجعة نقدُه
                        -- محسوم في عدّ شفته، فلا يحجز المتاح الحالي (0380).
                        AND NOT EXISTS (SELECT 1 FROM cashier_shifts ms
                                        WHERE ms.id = v.shift_id
                                          AND ms.status = 'closed'
                                          AND ms.review_status = 'pending')
                        AND v.branch_id = @branchId
                        AND (v.treasury_id = t.id OR v.to_treasury_id = t.id)), 0)
                    AS Vouchers,
                COALESCE((SELECT SUM(o.total_amount) FROM operating_expenses o
                            WHERE o.treasury_id = t.id AND o.branch_id = @branchId
                              AND o.status = 'DRAFT' AND o.shift_id IS NULL
                              AND (@excludeId::uuid IS NULL
                                   OR o.id <> @excludeId::uuid)), 0) AS DraftExpenses,
                -- حساب مشترك مع خزينة نشطة أخرى: رصيد الأستاذ وقيوده
                -- المسودة لا تُنسب لهذه الخزينة وحدها.
                EXISTS (SELECT 1 FROM treasuries o
                        WHERE o.id <> t.id AND o.is_active
                          AND o.account_id = t.account_id
                          AND (o.is_company_wide OR o.branch_id = @branchId
                               OR EXISTS (SELECT 1 FROM treasury_branches tb
                                          WHERE tb.treasury_id = o.id
                                            AND tb.branch_id = @branchId)))
                    AS SharedAccount,
                EXISTS (SELECT 1 FROM shift_cash_counts c
                        JOIN cashier_shifts p ON p.id = c.shift_id
                        WHERE c.treasury_id = t.id AND p.branch_id = @branchId
                          AND p.status = 'closed'
                          AND c.counted_cash IS NOT NULL) AS HasPrevCount
            FROM treasuries t WHERE t.id = @treasuryId
            """, new { treasuryId, branchId, excludeId = excludeExpenseId,
                today = DateTime.Today }, tx,
            cancellationToken: ct));

        // بلا عدّ سابق في الفرع على حساب مشترك (فورى 2 على حساب فورى):
        // أول المدة صفر، لا وراثة من رصيد الحساب ولا قيوده المسودة؛
        // سندات الخزينة نفسها ومسودات مصروفاتها تبقى محسوبة باسمها.
        var inheritLedger = !(parts.SharedAccount && !parts.HasPrevCount);
        var lines = new List<CashAvailabilityLine>
        {
            new()
            {
                LabelKey = inheritLedger
                    ? "treasury.cash_check.no_shift_ledger"
                    : "treasury.cash_check.opening_no_count",
                Amount = inheritLedger ? parts.Ledger : 0, IsOpening = true
            },
            new()
            {
                LabelKey = "treasury.cash_check.no_shift_draft_journal",
                Amount = inheritLedger ? parts.DraftJournal : 0
            },
            new()
            {
                LabelKey = "treasury.cash_check.no_shift_vouchers",
                Amount = parts.Vouchers
            },
            new()
            {
                LabelKey = "treasury.cash_check.draft_expenses",
                Amount = -parts.DraftExpenses
            }
        };
        return new TreasuryCashAvailability
        {
            TreasuryId = treasuryId, HasOpenShift = false, Lines = lines,
            Available = Math.Round(lines.Sum(l => l.Amount), 2,
                MidpointRounding.AwayFromZero)
        };
    }
}
