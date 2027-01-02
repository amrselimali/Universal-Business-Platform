using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// مستندات مكوّنات الشفت المفتوح في تفصيل فحص النقدية: أول المدة
/// (العدّ السابق وما بين الشفتات، أو صفر بلا عدّ سابق) وحركة
/// الشفت والقيود اليدوية/المسودة أثناءه — بنفس نوافذ حارس الخزينة
/// واستبعاداته ومعادلات إشاراته بالحرف، صفوفاً بدل مجاميع.
/// </summary>
public sealed partial class OperatingExpenseRepository
{
    /// <summary>مستندات مكوّن داخل شفت مفتوح؛ فارغة إن لا شفت مفتوحاً.</summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        OpenShiftDocumentsAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, string componentKey, CancellationToken ct, bool canViewSenior = false)
    {
        var shift = await connection.QuerySingleOrDefaultAsync<ShiftContext>(
            new CommandDefinition("""
            SELECT s.id AS ShiftId, s.opened_at AS OpenedAt,
                   prev.counted_cash AS CountedCash, prev.closed_at AS ClosedAt,
                   prev.code AS PrevCode, prev.expected_cash AS ExpectedCash,
                   prev.variance AS Variance
            FROM cashier_shifts s
            JOIN treasuries t ON t.id = @treasuryId
            LEFT JOIN LATERAL (
                SELECT c.counted_cash, p.closed_at, p.code, c.expected_cash,
                       c.variance
                FROM shift_cash_counts c
                JOIN cashier_shifts p ON p.id = c.shift_id
                WHERE c.treasury_id = t.id AND p.branch_id = @branchId
                  AND p.status = 'closed' AND c.counted_cash IS NOT NULL
                  AND p.closed_at < s.opened_at
                ORDER BY p.closed_at DESC LIMIT 1) prev ON true
            WHERE s.status = 'open' AND s.branch_id = @branchId
            """, new { treasuryId, branchId }, cancellationToken: ct));
        if (shift is null || shift.ShiftId == Guid.Empty)
            return Array.Empty<CashAvailabilityDetailLine>();

        switch (componentKey)
        {
            case "treasury.cash_check.opening_counted":
                // مصدر أول المدة: عدّ آخر شفت مقفول نفسه، بمتوقعه وفرقه.
                return new[]
                {
                    new CashAvailabilityDetailLine
                    {
                        Date = shift.ClosedAt?.DateTime,
                        DocumentKey = "treasury.cash_check.doc.shift_count",
                        DocumentNo = shift.PrevCode ?? "",
                        DescriptionKey = "treasury.cash_check.counted_note",
                        DescriptionArgs = new[]
                        {
                            (shift.ExpectedCash ?? 0).ToString("N2"),
                            (shift.Variance ?? 0).ToString("N2")
                        },
                        Amount = shift.CountedCash ?? 0
                    }
                };
            case "treasury.cash_check.opening_between":
                return shift.ClosedAt is { } closedAt
                    ? await RecordedMovementRowsAsync(connection, treasuryId,
                        branchId, closedAt, shift.OpenedAt, true, false, ct, canViewSenior)
                    : Array.Empty<CashAvailabilityDetailLine>();
            case "treasury.cash_check.opening_no_count":
                // بلا عدّ سابق أول المدة صفر بلا مستندات.
                return Array.Empty<CashAvailabilityDetailLine>();
            case "treasury.cash_check.journal_movement":
                return await RecordedMovementRowsAsync(connection, treasuryId,
                    branchId, shift.OpenedAt.AddTicks(-1), null,
                    false, false, ct);
            case "treasury.cash_check.shift_movement":
                return await ShiftMovementRowsAsync(connection, treasuryId,
                    branchId, shift, ct, canViewSenior);
            default:
                return Array.Empty<CashAvailabilityDetailLine>();
        }
    }

    /// <summary>
    /// حركة مسجلة في نافذة زمنية صفوفاً: نفس مكوّنات
    /// RecordedMovementAsync في الحارس (سندات وقيود يدوية/مسودة
    /// وتسليمات وسلف وتسويات) بنفس الشروط والإشارات.
    /// </summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        RecordedMovementRowsAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, DateTimeOffset from, DateTimeOffset? until,
            bool includeVouchers, bool journalDraftOnly, CancellationToken ct, bool canViewSenior = false,
            bool afterCount = false)
    {
        var rows = new List<CashAvailabilityDetailLine>(
            await JournalRowsAsync(connection, treasuryId, branchId, null,
                from, until, true, ct, journalDraftOnly, afterCount));
        if (includeVouchers)
        {
            rows.AddRange(await RecordedVoucherRowsAsync(connection, treasuryId,
                branchId, from, until, ct, afterCount));
            rows.AddRange(await OtherMovementRowsAsync(connection, treasuryId,
                branchId, from, until, null, ct, canViewSenior, afterCount));
        }
        return rows.OrderBy(r => r.Date).ThenBy(r => r.DocumentNo).ToList();
    }

    /// <summary>سندات الحركة المسجلة بين الشفتات بنفس شرط الحارس ومعادلته.</summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        RecordedVoucherRowsAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, DateTimeOffset from, DateTimeOffset? until,
            CancellationToken ct, bool afterCount = false)
    {
        var rows = await connection.QueryAsync<CashAvailabilityDetailLine>(
            new CommandDefinition("""
            SELECT v.doc_date AS Date,
                   'treasury.cash_check.doc.voucher_' || v.voucher_type
                       AS DocumentKey,
                   COALESCE(v.doc_no, '') AS DocumentNo,
                   TRIM(COALESCE(v.party_name, '') || ' ' ||
                        COALESCE(v.notes, '')) AS Description,
                   '' AS NoteKey,
                   CASE WHEN v.status = 'draft'
                        THEN 'treasury.cash_check.status.draft'
                        ELSE 'treasury.cash_check.status.posted' END AS StatusKey,
                   CASE
                       WHEN v.voucher_type = 'receipt'
                           THEN v.total_amount - v.provider_fee_total
                       WHEN v.voucher_type = 'payment' THEN -v.total_amount
                       WHEN v.voucher_type = 'transfer'
                            AND v.treasury_id = @treasuryId
                           THEN -(v.total_amount + v.fee_total)
                       WHEN v.voucher_type = 'transfer'
                            AND v.to_treasury_id = @treasuryId
                           THEN v.total_amount
                       ELSE 0 END AS Amount
            FROM vouchers v
            WHERE v.branch_id = @branchId AND v.status <> 'cancelled'
              AND v.created_at > @from
              AND (@until::timestamptz IS NULL
                   OR v.created_at < @until::timestamptz)
              AND (v.treasury_id = @treasuryId OR v.to_treasury_id = @treasuryId)
              AND (NOT @afterCount OR NOT EXISTS (
                    SELECT 1 FROM cashier_shifts ms
                    WHERE ms.id = v.shift_id AND ms.status = 'closed'))
              AND NOT EXISTS (SELECT 1 FROM operating_expenses o
                              WHERE o.voucher_id = v.id
                                AND (NOT @afterCount
                                     OR o.shift_id IS NOT NULL
                                     OR o.created_at <= @from
                                     OR o.status = 'DRAFT'))
            ORDER BY v.doc_date, v.created_at, v.doc_no
            """, new { treasuryId, branchId, from, until, afterCount },
                cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// حركة الشفت المفتوح صفوفاً: نفس معادلة TreasuryMovementAsync
    /// التي يستخدمها الحارس (بلا خصم مستندات المصروفات، فمسوداتها
    /// تُخصم في مكوّنها وحده) — سندات بمعادلتها الكاملة وتسليمات
    /// وسلف نقدية وتسويات حسابات وسيطة.
    /// </summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        ShiftMovementRowsAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, ShiftContext shift, CancellationToken ct, bool canViewSenior = false)
    {
        var rows = new List<CashAvailabilityDetailLine>(
            await connection.QueryAsync<CashAvailabilityDetailLine>(
                new CommandDefinition("""
                SELECT v.doc_date AS Date,
                       'treasury.cash_check.doc.voucher_' || v.voucher_type
                           AS DocumentKey,
                       COALESCE(v.doc_no, '') AS DocumentNo,
                       TRIM(COALESCE(v.party_name, '') || ' ' ||
                            COALESCE(v.notes, '')) AS Description,
                       '' AS NoteKey,
                       CASE WHEN v.status = 'draft'
                            THEN 'treasury.cash_check.status.draft'
                            ELSE 'treasury.cash_check.status.posted'
                            END AS StatusKey,
                       CASE
                           WHEN v.treasury_id = @treasuryId
                                AND v.is_shift_settlement
                                AND v.voucher_type = 'receipt'
                               THEN v.settlement_treasury_amount
                           WHEN v.treasury_id = @treasuryId
                                AND v.is_shift_settlement
                                AND v.voucher_type = 'payment'
                               THEN -v.settlement_treasury_amount
                           WHEN v.treasury_id = @treasuryId
                                AND v.voucher_type = 'receipt'
                                AND EXISTS (SELECT 1
                                    FROM customer_account_settlements bs
                                    WHERE bs.voucher_id = v.id)
                               THEN COALESCE((SELECT SUM(CASE
                                        WHEN cl.direction = 'collect'
                                            THEN cl.amount ELSE -cl.amount END)
                                    FROM customer_account_settlements bs
                                    JOIN customer_account_settlement_cash_lines cl
                                      ON cl.settlement_id = bs.id
                                    WHERE bs.voucher_id = v.id), -v.total_amount)
                           WHEN v.treasury_id = @treasuryId
                                AND v.voucher_type = 'receipt'
                               THEN v.total_amount - v.provider_fee_total
                           WHEN v.treasury_id = @treasuryId
                                AND v.voucher_type = 'payment'
                               THEN -v.total_amount
                           WHEN v.treasury_id = @treasuryId
                                AND v.voucher_type = 'transfer'
                               THEN -(v.total_amount + v.fee_total)
                           WHEN v.to_treasury_id = @treasuryId
                                AND v.voucher_type = 'transfer'
                               THEN v.total_amount
                           ELSE 0 END AS Amount
                FROM vouchers v
                WHERE v.branch_id = @branchId AND v.status <> 'cancelled'
                  AND v.created_at >= @openedAt
                  -- نفس استبعاد الحارس: سند شفت آخر لا يدخل حركة
                  -- الشفت المفتوح ولو أُنشئ أثناءه (ترحيل مصروفات
                  -- شفت سابق عند اعتماد مراجعته).
                  AND (v.shift_id IS NULL OR v.shift_id = @shiftId)
                  AND (v.treasury_id = @treasuryId
                       OR v.to_treasury_id = @treasuryId)
                ORDER BY v.doc_date, v.created_at, v.doc_no
                """, new { treasuryId, branchId, openedAt = shift.OpenedAt,
                        shiftId = shift.ShiftId },
                    cancellationToken: ct)));
        rows.AddRange(await OtherMovementRowsAsync(connection, treasuryId,
            branchId, shift.OpenedAt, null, shift.ShiftId, ct, canViewSenior));
        return rows.OrderBy(r => r.Date).ThenBy(r => r.DocumentNo).ToList();
    }

    /// <summary>
    /// تسليمات نقدية وسلف موظفين وتسويات حسابات وسيطة صفوفاً بإشارات
    /// الحارس: بنافذة بين الشفتات إن غاب الشفت، وبشروط حركة الشفت
    /// (منذ الفتح، والتسوية المربوطة بالشفت دائماً) إن حُدد.
    /// </summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        OtherMovementRowsAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, DateTimeOffset from, DateTimeOffset? until,
            Guid? shiftId, CancellationToken ct, bool canViewSenior = false,
            bool afterCount = false)
    {
        var rows = await connection.QueryAsync<CashAvailabilityDetailLine>(
            new CommandDefinition("""
            SELECT h.doc_date AS Date,
                   'treasury.cash_check.doc.cash_handover' AS DocumentKey,
                   '' AS DocumentNo,
                   TRIM(COALESCE(a.name_ar, '') || ' ' ||
                        COALESCE(h.notes, '')) AS Description,
                   '' AS NoteKey, '' AS StatusKey,
                   -(h.amount + h.commission_amount) AS Amount
            FROM cash_handovers h
            LEFT JOIN accounts a ON a.id = h.clearing_account_id
            WHERE h.treasury_id = @treasuryId AND h.branch_id = @branchId
              AND h.shift_id IS NULL
              AND ((@shiftId::uuid IS NOT NULL AND h.created_at >= @from)
                   OR (@shiftId::uuid IS NULL AND h.created_at > @from
                       AND (@until::timestamptz IS NULL
                            OR h.created_at < @until::timestamptz)))
            UNION ALL
            SELECT a.doc_date,
                   'treasury.cash_check.doc.employee_advance',
                   COALESCE(a.doc_no, ''),
                   TRIM(COALESCE(CASE WHEN e.is_senior_management
                                           AND NOT @canViewSenior
                                      THEN 'موظف إدارة عليا' ELSE e.name_ar END, '')
                        || ' ' || COALESCE(a.notes, '')),
                   '', 'treasury.cash_check.status.posted', -a.amount
            FROM employee_advances a
            LEFT JOIN employees e ON e.id = a.employee_id
            WHERE a.treasury_id = @treasuryId AND a.branch_id = @branchId
              AND a.status = 'posted'
              AND NOT EXISTS (SELECT 1 FROM treasury_methods m
                              WHERE m.id = a.treasury_method_id
                                AND m.clearing_account_id IS NOT NULL)
              AND ((@shiftId::uuid IS NOT NULL AND a.created_at >= @from)
                   OR (@shiftId::uuid IS NULL AND a.created_at > @from
                       AND (@until::timestamptz IS NULL
                            OR a.created_at < @until::timestamptz)))
            UNION ALL
            -- دفعات مرتبات من الخزينة داخل الشفت (0309) — نفس شرط TreasuryMovementAsync.
            -- بين الشفتات وبعد العدّ يمثلها قيدها في صفوف القيود،
            -- فلا تظهر هنا ثانية وإلا لم يقفل التفصيل على رقمه.
            SELECT COALESCE(p.paid_at::date, p.created_at::date),
                   'treasury.cash_check.doc.payroll_payment',
                   '',
                   'مرتبات مدفوعة — ' || COALESCE(m.name_ar, p.payment_method_code),
                   '', CASE WHEN pe.status = 'posted'
                            THEN 'treasury.cash_check.status.posted'
                            ELSE 'treasury.cash_check.status.draft' END,
                   -(p.amount + p.transfer_fee)
            FROM payroll_payments p
            JOIN journal_entries pe ON pe.id = p.journal_entry_id
            LEFT JOIN treasury_methods m ON m.code = p.payment_method_code
                                        AND m.treasury_id = p.treasury_id
            WHERE p.treasury_id = @treasuryId AND pe.branch_id = @branchId
              AND p.status = 'paid'
              AND ((@shiftId::uuid IS NOT NULL
                    AND (pe.shift_id = @shiftId::uuid
                         OR (pe.shift_id IS NULL AND p.created_at >= @from)))
                   OR (@shiftId::uuid IS NULL AND p.created_at > @from
                       AND (@until::timestamptz IS NULL
                            OR p.created_at < @until::timestamptz)))
            UNION ALL
            SELECT cs.doc_date,
                   'treasury.cash_check.doc.clearing_settlement',
                   COALESCE(cs.reference, ''),
                   COALESCE(a.name_ar, ''),
                   '', '', cs.amount
            FROM treasury_clearing_settlements cs
            LEFT JOIN accounts a ON a.id = cs.clearing_account_id
            WHERE cs.treasury_id = @treasuryId AND cs.branch_id = @branchId
              AND (NOT @afterCount OR cs.shift_id IS NULL)
              AND ((@shiftId::uuid IS NOT NULL
                    AND (cs.shift_id = @shiftId::uuid
                         OR (cs.shift_id IS NULL AND cs.created_at >= @from)))
                   OR (@shiftId::uuid IS NULL AND cs.created_at > @from
                       AND (@until::timestamptz IS NULL
                            OR cs.created_at < @until::timestamptz)))
            ORDER BY 1, 3
            """, new { treasuryId, branchId, from, until, shiftId, canViewSenior, afterCount },
                cancellationToken: ct));
        return rows.ToList();
    }
}
