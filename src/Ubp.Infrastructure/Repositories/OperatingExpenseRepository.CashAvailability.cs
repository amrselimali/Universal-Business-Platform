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

    /// <summary>مكوّنات المتاح بلا شفت مفتوح، بنفس عبارات الحارس الأصلية.</summary>
    private static async Task<TreasuryCashAvailability> NoShiftCashBreakdownAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid treasuryId, Guid branchId,
        Guid? excludeExpenseId, CancellationToken ct)
    {
        await LockTreasuryRowAsync(connection, tx, treasuryId, ct);
        var parts = await connection.QuerySingleAsync<(decimal Ledger, decimal DraftJournal,
            decimal Vouchers, decimal DraftExpenses)>(new CommandDefinition("""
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
                        AND v.branch_id = @branchId
                        AND (v.treasury_id = t.id OR v.to_treasury_id = t.id)), 0)
                    AS Vouchers,
                COALESCE((SELECT SUM(o.total_amount) FROM operating_expenses o
                            WHERE o.treasury_id = t.id AND o.branch_id = @branchId
                              AND o.status = 'DRAFT'
                              AND (@excludeId::uuid IS NULL
                                   OR o.id <> @excludeId::uuid)), 0) AS DraftExpenses
            FROM treasuries t WHERE t.id = @treasuryId
            """, new { treasuryId, branchId, excludeId = excludeExpenseId,
                today = DateTime.Today }, tx,
            cancellationToken: ct));

        var lines = new List<CashAvailabilityLine>
        {
            new()
            {
                LabelKey = "treasury.cash_check.no_shift_ledger",
                Amount = parts.Ledger, IsOpening = true
            },
            new()
            {
                LabelKey = "treasury.cash_check.no_shift_draft_journal",
                Amount = parts.DraftJournal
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
