using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public partial interface ITreasuryRepository
{
    /// <summary>
    /// مطابقة «الإيراد النقدي × تحصيلات الشفتات» لفرع وفترة: الرقمان
    /// بمعادلتيهما الأصليتين والفرق مفككًا لمكوناته السبعة إيصالًا إيصالًا.
    /// </summary>
    Task<CollectionReconciliation> GetCollectionReconciliationAsync(Guid branchId,
        DateTime from, DateTime to, CancellationToken ct = default);
}

/// <summary>
/// تفكيك فرق (تحصيلات الشفتات − الإيراد النقدي) من تعريفيهما نفسيهما:
/// الإيراد النقدي = BranchCollectionProvider (إيصالات مرتبطة بشفت مقفول
/// تاريخ إقفاله داخل الفترة + تسويات عملاء − تسويات دكتور خارجي + جلسات
/// موظفين + تحميلات)، وتحصيلات الشفتات = مجموع ReceiptsTotal للشفتات
/// المعروضة في القائمة (المفتوحة داخل الفترة، أحدث 300) حيث يُحسب الإيصال
/// بوقت إنشائه داخل نافذة الشفت بغض النظر عن ربطه، وسند تسوية العميلة
/// بالسالب. كل مكوّن هنا مشتق جبريًا من التعريفين فمجموعها = الفرق تمامًا.
/// </summary>
public sealed partial class TreasuryRepository
{
    private const string DisplayedShiftsCte = """
        displayed AS (
            SELECT s.id, s.code, s.opened_at, s.closed_at FROM cashier_shifts s
            WHERE s.branch_id = @branchId
              AND s.opened_at::date BETWEEN @from AND @to
            ORDER BY s.opened_at DESC, s.id DESC LIMIT 300
        ), closed_shifts AS (
            SELECT s.id, s.code, s.opened_at, s.closed_at FROM cashier_shifts s
            WHERE s.branch_id = @branchId AND s.closed_at IS NOT NULL
              AND s.closed_at::date BETWEEN @from AND @to
        )
        """;

    private sealed class ReconReceiptRow
    {
        public string? DocNo { get; set; }
        public DateTime DocDate { get; set; }
        public decimal TotalAmount { get; set; }
        public string? PartyName { get; set; }
        public string? LinkedShiftCode { get; set; }
        public bool LinkedClosed { get; set; }
        public bool IsSettlement { get; set; }
        public int CountedCount { get; set; }
        public string? CountedCodes { get; set; }
        public bool ViaWindow { get; set; }
    }

    private sealed class ReconSettlementRow
    {
        public DateTime CreatedAt { get; set; }
        public string? CustomerName { get; set; }
        public string? Direction { get; set; }
        public decimal? CashAmount { get; set; }
        public string? VoucherNo { get; set; }
        public decimal? VoucherTotal { get; set; }
    }

    private sealed class ReconSimpleRow
    {
        public string? DocNo { get; set; }
        public DateTime DocDate { get; set; }
        public decimal Amount { get; set; }
        public string? PartyName { get; set; }
        public string? LinkedShiftCode { get; set; }
        public bool InDisplayed { get; set; }
        public bool InClosed { get; set; }
    }

    public async Task<CollectionReconciliation> GetCollectionReconciliationAsync(
        Guid branchId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var p = new { branchId, from = from.Date, to = to.Date };

        // الرقمان بمعادلتيهما الأصليتين حرفيًا: الإيراد النقدي من
        // BranchCollectionProvider، وتحصيلات الشفتات مجموع ReceiptsTotal
        // للشفتات المعروضة في القائمة (أحدث 300 مفتوحة داخل الفترة).
        var totals = await connection.QuerySingleAsync<(decimal CashRevenue,
            decimal ShiftCollections)>(new CommandDefinition($$"""
            WITH {{DisplayedShiftsCte}}, cr_receipts AS (
                SELECT v.total_amount AS amount FROM vouchers v
                JOIN closed_shifts cs ON cs.id = v.shift_id
                WHERE v.voucher_type = 'receipt' AND v.status <> 'cancelled'
                  AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs
                                  WHERE bs.voucher_id = v.id)
            ), cr_settlements AS (
                SELECT CASE WHEN cl.direction = 'collect' THEN cl.amount
                            WHEN cl.direction = 'refund' THEN -cl.amount
                            WHEN v.id IS NOT NULL THEN -v.total_amount
                            ELSE 0 END AS amount
                FROM customer_account_settlements s
                LEFT JOIN customer_account_settlement_cash_lines cl
                       ON cl.settlement_id = s.id
                LEFT JOIN vouchers v ON v.id = s.voucher_id
                WHERE s.branch_id = @branchId
                  AND s.created_at::date BETWEEN @from AND @to
            ), cr_doctor AS (
                SELECT (-v.total_amount) AS amount FROM vouchers v
                WHERE v.branch_id = @branchId AND v.voucher_type = 'payment'
                  AND v.is_shift_settlement AND v.status <> 'cancelled'
                  AND v.created_at::date BETWEEN @from AND @to
            ), cr_sessions AS (
                SELECT es.total_amount AS amount FROM employee_sessions es
                WHERE es.branch_id = @branchId AND es.status <> 'cancelled'
                  AND (EXISTS (SELECT 1 FROM closed_shifts cs WHERE cs.id = es.shift_id)
                       OR (es.shift_id IS NULL
                           AND EXISTS (SELECT 1 FROM closed_shifts cs
                                       WHERE es.created_at >= cs.opened_at
                                         AND es.created_at <= cs.closed_at)))
            ), cr_charges AS (
                SELECT bc.amount AS amount FROM booking_charges bc
                JOIN closed_shifts cs ON cs.id = bc.shift_id
                WHERE bc.branch_id = @branchId AND bc.status <> 'cancelled'
            )
            SELECT
              (SELECT COALESCE(SUM(amount), 0) FROM (
                  SELECT amount FROM cr_receipts UNION ALL SELECT amount FROM cr_settlements
                  UNION ALL SELECT amount FROM cr_doctor
                  UNION ALL SELECT amount FROM cr_sessions
                  UNION ALL SELECT amount FROM cr_charges) t) AS CashRevenue,
              (SELECT COALESCE(SUM(
                  COALESCE((SELECT SUM(CASE WHEN EXISTS (
                               SELECT 1 FROM customer_account_settlements bs
                               WHERE bs.voucher_id = v.id)
                           THEN -v.total_amount ELSE v.total_amount END)
                           FROM vouchers v
                           WHERE v.branch_id = @branchId AND v.voucher_type = 'receipt'
                             AND v.status <> 'cancelled'
                             AND ((v.created_at >= d.opened_at
                                   AND (d.closed_at IS NULL
                                        OR v.created_at <= d.closed_at))
                                  OR (v.shift_id = d.id
                                      AND v.receipt_type IN ('REVERSAL', 'ADJUSTED')))), 0)
                  + COALESCE((SELECT SUM(es.total_amount) FROM employee_sessions es
                              WHERE es.branch_id = @branchId AND es.shift_id = d.id
                                AND es.status <> 'cancelled'), 0)), 0)
               FROM displayed d) AS ShiftCollections
            """, p, cancellationToken: ct));

        var receipts = (await connection.QueryAsync<ReconReceiptRow>(
            new CommandDefinition($"""
            WITH {DisplayedShiftsCte}
            SELECT v.doc_no AS DocNo, v.doc_date AS DocDate,
                   v.total_amount AS TotalAmount, v.party_name AS PartyName,
                   ls.code AS LinkedShiftCode,
                   EXISTS (SELECT 1 FROM closed_shifts cs WHERE cs.id = v.shift_id)
                       AS LinkedClosed,
                   EXISTS (SELECT 1 FROM customer_account_settlements bs
                           WHERE bs.voucher_id = v.id) AS IsSettlement,
                   counted.n AS CountedCount, counted.codes AS CountedCodes,
                   COALESCE(counted.via_window, false) AS ViaWindow
            FROM vouchers v
            LEFT JOIN cashier_shifts ls ON ls.id = v.shift_id
            LEFT JOIN LATERAL (
                SELECT count(*)::int AS n,
                       string_agg(d.code, '، ' ORDER BY d.opened_at) AS codes,
                       bool_or(v.created_at >= d.opened_at
                               AND (d.closed_at IS NULL
                                    OR v.created_at <= d.closed_at)) AS via_window
                FROM displayed d
                WHERE (v.created_at >= d.opened_at
                       AND (d.closed_at IS NULL OR v.created_at <= d.closed_at))
                   OR (v.shift_id = d.id
                       AND v.receipt_type IN ('REVERSAL', 'ADJUSTED'))
            ) counted ON true
            WHERE v.branch_id = @branchId AND v.voucher_type = 'receipt'
              AND v.status <> 'cancelled'
              AND (counted.n > 0
                   OR (EXISTS (SELECT 1 FROM closed_shifts cs WHERE cs.id = v.shift_id)
                       AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs
                                       WHERE bs.voucher_id = v.id)))
            ORDER BY v.created_at, v.doc_no
            """, p, cancellationToken: ct))).ToList();

        var settlements = (await connection.QueryAsync<ReconSettlementRow>(
            new CommandDefinition("""
            SELECT s.created_at AS CreatedAt, c.name_ar AS CustomerName,
                   cl.direction AS Direction, cl.amount AS CashAmount,
                   v.doc_no AS VoucherNo, v.total_amount AS VoucherTotal
            FROM customer_account_settlements s
            JOIN customers c ON c.id = s.customer_id
            LEFT JOIN customer_account_settlement_cash_lines cl
                   ON cl.settlement_id = s.id
            LEFT JOIN vouchers v ON v.id = s.voucher_id
            WHERE s.branch_id = @branchId
              AND s.created_at::date BETWEEN @from AND @to
            ORDER BY s.created_at
            """, p, cancellationToken: ct))).ToList();

        var doctor = (await connection.QueryAsync<ReconSimpleRow>(
            new CommandDefinition("""
            SELECT v.doc_no AS DocNo, v.doc_date AS DocDate,
                   v.total_amount AS Amount, v.party_name AS PartyName,
                   ls.code AS LinkedShiftCode
            FROM vouchers v
            LEFT JOIN cashier_shifts ls ON ls.id = v.shift_id
            WHERE v.branch_id = @branchId AND v.voucher_type = 'payment'
              AND v.is_shift_settlement AND v.status <> 'cancelled'
              AND v.created_at::date BETWEEN @from AND @to
            ORDER BY v.created_at, v.doc_no
            """, p, cancellationToken: ct))).ToList();

        var sessions = (await connection.QueryAsync<ReconSimpleRow>(
            new CommandDefinition($"""
            WITH {DisplayedShiftsCte}
            SELECT es.doc_no AS DocNo, es.session_date AS DocDate,
                   es.total_amount AS Amount, es.employee_name AS PartyName,
                   ls.code AS LinkedShiftCode,
                   EXISTS (SELECT 1 FROM displayed d WHERE d.id = es.shift_id)
                       AS InDisplayed,
                   (EXISTS (SELECT 1 FROM closed_shifts cs WHERE cs.id = es.shift_id)
                    OR (es.shift_id IS NULL
                        AND EXISTS (SELECT 1 FROM closed_shifts cs
                                    WHERE es.created_at >= cs.opened_at
                                      AND es.created_at <= cs.closed_at)))
                       AS InClosed
            FROM employee_sessions es
            LEFT JOIN cashier_shifts ls ON ls.id = es.shift_id
            WHERE es.branch_id = @branchId AND es.status <> 'cancelled'
              AND (EXISTS (SELECT 1 FROM displayed d WHERE d.id = es.shift_id)
                   OR EXISTS (SELECT 1 FROM closed_shifts cs WHERE cs.id = es.shift_id)
                   OR (es.shift_id IS NULL
                       AND EXISTS (SELECT 1 FROM closed_shifts cs
                                   WHERE es.created_at >= cs.opened_at
                                     AND es.created_at <= cs.closed_at)))
            ORDER BY es.created_at
            """, p, cancellationToken: ct))).ToList();

        var charges = (await connection.QueryAsync<ReconSimpleRow>(
            new CommandDefinition($"""
            WITH {DisplayedShiftsCte}
            SELECT bc.doc_no AS DocNo, bc.doc_date AS DocDate, bc.amount AS Amount,
                   COALESCE(bc.employee_name, c.name_ar) AS PartyName,
                   ls.code AS LinkedShiftCode
            FROM booking_charges bc
            JOIN closed_shifts cs ON cs.id = bc.shift_id
            LEFT JOIN customers c ON c.id = bc.customer_id
            LEFT JOIN cashier_shifts ls ON ls.id = bc.shift_id
            WHERE bc.branch_id = @branchId AND bc.status <> 'cancelled'
            ORDER BY bc.created_at
            """, p, cancellationToken: ct))).ToList();

        var lines = CollectionReconciliationKeys.All.ToDictionary(k => k,
            _ => new List<CollectionReconciliationLine>());
        void Add(string key, CollectionReconciliationLine line) => lines[key].Add(line);

        foreach (var r in receipts)
        {
            var a = r.TotalAmount;
            CollectionReconciliationLine Line(decimal amount, string reason) =>
                new(r.DocNo, r.DocDate, r.PartyName, amount,
                    r.LinkedShiftCode, r.CountedCodes, reason);
            if (r.IsSettlement)
            {
                // سند تسوية العميلة يُحسب في تحصيلات الشفتات بالسالب،
                // ولا يدخل مكوّن إيصالات الإيراد النقدي أصلًا.
                if (r.CountedCount >= 1)
                    Add(CollectionReconciliationKeys.CustomerSettlements,
                        Line(-a, "settlement_voucher_in_shifts"));
                if (r.CountedCount > 1)
                    Add(CollectionReconciliationKeys.Duplicate,
                        Line(-(r.CountedCount - 1) * a, "duplicate"));
                continue;
            }
            if (r.CountedCount == 0 && r.LinkedClosed)
                Add(CollectionReconciliationKeys.InClosedNotDisplayed,
                    Line(-a, "linked_closed_outside_displayed"));
            if (r.CountedCount >= 1 && !r.LinkedClosed)
                Add(CollectionReconciliationKeys.InDisplayedNotClosed,
                    Line(a, r.ViaWindow
                        ? "in_displayed_window_not_closed"
                        : "linked_reversal_not_closed"));
            if (r.CountedCount > 1)
                Add(CollectionReconciliationKeys.Duplicate,
                    Line((r.CountedCount - 1) * a, "duplicate"));
        }

        foreach (var s in settlements)
        {
            // مكوّن تسويات العملاء في الإيراد النقدي وحده، فيدخل الفرق بعكسه.
            var (amount, reason) = s.Direction switch
            {
                "collect" => (-(s.CashAmount ?? 0m), "settlement_collect"),
                "refund" => (s.CashAmount ?? 0m, "settlement_refund"),
                _ when s.VoucherTotal is { } vt => (vt, "settlement_voucher_fallback"),
                _ => (0m, "settlement_zero")
            };
            if (amount != 0m)
                Add(CollectionReconciliationKeys.CustomerSettlements,
                    new CollectionReconciliationLine(s.VoucherNo, s.CreatedAt.Date,
                        s.CustomerName, amount, null, null, reason));
        }

        foreach (var d in doctor)
            Add(CollectionReconciliationKeys.DoctorSettlements,
                new CollectionReconciliationLine(d.DocNo, d.DocDate, d.PartyName,
                    d.Amount, d.LinkedShiftCode, null, "doctor_settlement"));

        foreach (var es in sessions)
        {
            var amount = (es.InDisplayed ? es.Amount : 0m)
                       - (es.InClosed ? es.Amount : 0m);
            if (amount == 0m) continue;
            Add(CollectionReconciliationKeys.EmployeeSessions,
                new CollectionReconciliationLine(es.DocNo, es.DocDate, es.PartyName,
                    amount, es.LinkedShiftCode,
                    es.InDisplayed ? es.LinkedShiftCode : null,
                    es.InDisplayed ? "session_in_displayed_only"
                                   : "session_in_closed_only"));
        }

        foreach (var bc in charges)
            Add(CollectionReconciliationKeys.Charges,
                new CollectionReconciliationLine(bc.DocNo, bc.DocDate, bc.PartyName,
                    -bc.Amount, bc.LinkedShiftCode, null, "charge_in_closed"));

        return new CollectionReconciliation(totals.CashRevenue,
            totals.ShiftCollections,
            CollectionReconciliationKeys.All
                .Select(k => new CollectionReconciliationComponent(k, lines[k]))
                .ToList());
    }
}
