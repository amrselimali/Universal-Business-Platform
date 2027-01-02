using System.Data;
using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تفصيل كل رقم في فحص النقدية المتاحة عند الضغط عليه: مستنداته سطراً
/// سطراً بنفس شروط حارس الخزينة بالحرف — الرقم المتوقع يُقرأ من تفصيل
/// الحارس نفسه (<see cref="CashAvailableBreakdownAsync"/>) لا من حساب
/// موازٍ، وسطور المستندات تعيد عبارات الحارس نفسها صفوفاً بدل مجموع،
/// فيقفل مجموعها على الرقم المضغوط وأي فرق يظهر صريحاً في الواجهة.
/// </summary>
public sealed partial class OperatingExpenseRepository
{
    /// <summary>سياق الشفت المفتوح وآخر عدّ سابق كما يقرأهما الحارس.</summary>
    private sealed class ShiftContext
    {
        public Guid ShiftId { get; set; }
        public DateTimeOffset OpenedAt { get; set; }
        public decimal? CountedCash { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public string? PrevCode { get; set; }
        public decimal? ExpectedCash { get; set; }
        public decimal? Variance { get; set; }
    }

    /// <summary>
    /// تفصيل رقم مضغوط لخزينة داخل فرع؛ null إن كانت الخزينة غير ظاهرة
    /// للفرع أو تغيّرت الحالة (فتح/إغلاق شفت) فلم يعد المكوّن موجوداً.
    /// </summary>
    internal static async Task<CashAvailabilityDetail?> CashAvailabilityDetailAsync(
        NpgsqlConnection connection, Guid branchId, Guid treasuryId,
        string componentKey, CancellationToken ct, bool canViewSenior = false)
    {
        var head = await connection.QuerySingleOrDefaultAsync<(string BranchName,
            string TreasuryCode, string TreasuryName)>(new CommandDefinition("""
            SELECT b.name_ar AS BranchName, t.code AS TreasuryCode,
                   t.name_ar AS TreasuryName
            FROM branches b, treasuries t
            WHERE b.id = @branchId AND t.id = @treasuryId AND t.is_active
              AND NOT t.payroll_only
              AND (t.is_company_wide OR t.branch_id = @branchId
                   OR EXISTS (SELECT 1 FROM treasury_branches tb
                              WHERE tb.treasury_id = t.id
                                AND tb.branch_id = @branchId))
            """, new { branchId, treasuryId }, cancellationToken: ct));
        if (head.BranchName is null) return null;

        // الرقم المتوقع من حساب الحارس نفسه لحظة الضغط.
        var breakdown = await CashAvailableBreakdownAsync(connection, null,
            treasuryId, branchId, null, ct);
        var detail = new CashAvailabilityDetail
        {
            BranchId = branchId, BranchName = head.BranchName,
            TreasuryId = treasuryId, TreasuryCode = head.TreasuryCode,
            TreasuryName = head.TreasuryName, TitleKey = componentKey
        };

        if (componentKey is CashAvailabilityKeys.LastCounted
            or CashAvailabilityKeys.CountedDifference
            or CashAvailabilityKeys.CountedDifferenceResidual)
            return await CountedDifferenceDetailAsync(connection, treasuryId,
                branchId, componentKey, breakdown, detail, ct, canViewSenior);

        if (componentKey == CashAvailabilityKeys.Closing)
        {
            // آخر المدة يبيّن مكوّناته: أول المدة ثم الحركات، وكل مكوّن
            // يُضغط بدوره لعرض مستنداته.
            detail.TitleKey = CashAvailabilityKeys.Closing;
            detail.ExpectedAmount = breakdown.Available;
            detail.Lines = ComponentRows(breakdown, openingOnly: false);
            return detail;
        }
        if (componentKey == CashAvailabilityKeys.OpeningTotal)
        {
            detail.TitleKey = "treasury.opening_period";
            detail.ExpectedAmount = breakdown.Opening;
            var opening = breakdown.Lines.Where(l => l.IsOpening).ToList();
            if (opening.Count != 1)
            {
                detail.Lines = ComponentRows(breakdown, openingOnly: true);
                return detail;
            }
            // مكوّن افتتاح واحد: مستنداته مباشرة بلا ضغطة إضافية.
            componentKey = opening[0].LabelKey;
        }

        var line = breakdown.Lines.SingleOrDefault(l => l.LabelKey == componentKey);
        if (line is null) return null;
        if (detail.TitleKey == CashAvailabilityKeys.OpeningTotal)
            detail.TitleKey = "treasury.opening_period";
        else if (detail.TitleKey != "treasury.opening_period")
            detail.TitleKey = componentKey;
        detail.ExpectedAmount = componentKey == detail.TitleKey
            || detail.TitleKey == "treasury.opening_period"
            ? (detail.TitleKey == "treasury.opening_period"
                ? breakdown.Opening : line.Amount)
            : line.Amount;
        detail.Lines = await ComponentDocumentsAsync(connection, treasuryId,
            branchId, componentKey, breakdown, ct, canViewSenior);
        return detail;
    }

    /// <summary>سطور مكوّنات: أول المدة مجمعة مرة واحدة ثم الحركات.</summary>
    private static IReadOnlyList<CashAvailabilityDetailLine> ComponentRows(
        TreasuryCashAvailability breakdown, bool openingOnly)
    {
        if (openingOnly)
            return breakdown.Lines.Where(l => l.IsOpening).Select(l =>
                new CashAvailabilityDetailLine
                {
                    DocumentKey = l.LabelKey, Amount = l.Amount,
                    DrillKey = l.LabelKey,
                    NoteKey = "treasury.cash_check.detail_press_hint"
                }).ToList();
        var rows = new List<CashAvailabilityDetailLine>
        {
            new()
            {
                DocumentKey = "treasury.opening_period",
                Amount = breakdown.Opening,
                DrillKey = CashAvailabilityKeys.OpeningTotal,
                NoteKey = "treasury.cash_check.detail_press_hint"
            }
        };
        rows.AddRange(breakdown.Lines.Where(l => !l.IsOpening).Select(l =>
            new CashAvailabilityDetailLine
            {
                DocumentKey = l.LabelKey, Amount = l.Amount,
                DrillKey = l.LabelKey,
                NoteKey = "treasury.cash_check.detail_press_hint"
            }));
        return rows;
    }

    /// <summary>مستندات مكوّن واحد بنفس عبارات الحارس التي جمعت رقمه.</summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        ComponentDocumentsAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, string componentKey,
            TreasuryCashAvailability breakdown, CancellationToken ct,
            bool canViewSenior = false)
    {
        switch (componentKey)
        {
            case "treasury.cash_check.no_shift_ledger":
                return await JournalRowsAsync(connection, treasuryId, branchId,
                    "posted", null, null, false, ct);
            case "treasury.cash_check.no_shift_draft_journal":
                // حساب مشترك بلا عدّ سابق: القيود المسودة على الحساب
                // لا تُنسب لهذه الخزينة، فالمكوّن صفر بلا مستندات.
                return breakdown.Lines.Any(l =>
                        l.LabelKey == "treasury.cash_check.opening_no_count")
                    ? Array.Empty<CashAvailabilityDetailLine>()
                    : await JournalRowsAsync(connection, treasuryId, branchId,
                        "draft", null, null, false, ct);
            case "treasury.cash_check.no_shift_vouchers":
                return await NoShiftVoucherRowsAsync(connection, treasuryId,
                    branchId, ct);
            case "treasury.cash_check.draft_expenses":
                return await DraftExpenseRowsAsync(connection, treasuryId,
                    branchId, breakdown, ct);
            case "treasury.cash_check.after_count_movement":
                return breakdown.LastCountedAt is { } countedAt
                    ? await RecordedMovementRowsAsync(connection, treasuryId,
                        branchId, countedAt, null, true, false, ct,
                        canViewSenior, afterCount: true)
                    : Array.Empty<CashAvailabilityDetailLine>();
            case "treasury.cash_check.opening_counted":
            case "treasury.cash_check.opening_no_count":
                if (!breakdown.HasOpenShift)
                    return componentKey
                            == "treasury.cash_check.opening_counted"
                        ? await NoShiftCountedDocumentsAsync(connection,
                            treasuryId, branchId, ct)
                        : Array.Empty<CashAvailabilityDetailLine>();
                return await OpenShiftDocumentsAsync(connection, treasuryId,
                    branchId, componentKey, ct, canViewSenior);
            case "treasury.cash_check.opening_between":
            case "treasury.cash_check.shift_movement":
            case "treasury.cash_check.journal_movement":
                return await OpenShiftDocumentsAsync(connection, treasuryId,
                    branchId, componentKey, ct, canViewSenior);
            default:
                return Array.Empty<CashAvailabilityDetailLine>();
        }
    }

    /// <summary>مصدر أول المدة بلا شفت مفتوح: عدّ آخر شفت مقفول نفسه.</summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        NoShiftCountedDocumentsAsync(NpgsqlConnection connection,
            Guid treasuryId, Guid branchId, CancellationToken ct)
    {
        var count = await LastCountedCashAsync(connection, treasuryId,
            branchId, ct);
        return count is null
            ? Array.Empty<CashAvailabilityDetailLine>()
            : new[]
            {
                CountLine(count, count.CountedCash,
                    "treasury.cash_check.counted_note")
            };
    }

    /// <summary>
    /// قيود على حساب الخزينة صفوفاً: نفس شرط الحارس (فرع وتاريخ رأس
    /// القيد وحالته ونافذة إنشائه واستبعاد المصادر الممثلة بمستند آخر)،
    /// مجمعة على مستوى القيد الواحد بمبلغه بإشارته.
    /// </summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        JournalRowsAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, string? status, DateTimeOffset? createdAfter,
            DateTimeOffset? createdBefore, bool excludeRepresented,
            CancellationToken ct, bool draftOnly = false, bool afterCount = false)
    {
        var rows = await connection.QueryAsync<CashAvailabilityDetailLine>(
            new CommandDefinition("""
            SELECT e.entry_date AS Date,
                   'treasury.cash_check.doc.journal_entry' AS DocumentKey,
                   COALESCE(e.entry_no, '') AS DocumentNo,
                   COALESCE(NULLIF(e.description, ''),
                            MAX(NULLIF(l.description, '')), '') AS Description,
                   'treasury.cash_check.source.' || e.source_type AS NoteKey,
                   CASE WHEN e.status = 'draft'
                        THEN 'treasury.cash_check.status.draft'
                        ELSE 'treasury.cash_check.status.posted' END AS StatusKey,
                   SUM(l.debit - l.credit) AS Amount
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            JOIN treasuries t ON t.id = @treasuryId AND t.account_id = l.account_id
            WHERE e.branch_id = @branchId
              AND e.entry_date <= @today::date
              AND (@status::text IS NULL AND (e.status = 'draft'
                        OR (NOT @draftOnly AND e.status = 'posted'))
                   OR e.status = @status::text)
              AND (@createdAfter::timestamptz IS NULL
                   OR e.created_at > @createdAfter::timestamptz)
              AND (@createdBefore::timestamptz IS NULL
                   OR e.created_at < @createdBefore::timestamptz)
              AND (NOT @excludeRepresented OR e.source_type NOT IN ('voucher',
                    'operating_expense', 'employee_advance', 'cash_handover',
                    'clearing_settlement', 'cash_shift', 'review_adjustment'))
              AND (NOT @afterCount OR e.shift_id IS NULL OR NOT EXISTS (
                    SELECT 1 FROM cashier_shifts ms
                    WHERE ms.id = e.shift_id AND ms.status = 'closed'))
            GROUP BY e.id, e.entry_date, e.entry_no, e.description,
                     e.source_type, e.status, e.created_at
            ORDER BY e.entry_date, e.created_at, e.entry_no
            """, new
            {
                treasuryId, branchId, status, createdAfter, createdBefore,
                excludeRepresented, draftOnly, afterCount, today = DateTime.Today
            }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// سندات بلا قيد بلا شفت بشرط الحارس وإشارته؛ النافذة لتفصيل الفرق.
    /// </summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        NoShiftVoucherRowsAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, CancellationToken ct, DateTimeOffset? createdAfter = null,
            DateTimeOffset? createdBefore = null)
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
            WHERE v.journal_entry_id IS NULL AND v.status IN ('draft', 'posted')
              -- نفس استبعاد الحارس: سند فائت مربوط بشفت مغلق تحت
              -- المراجعة محسوم في عدّ شفته فلا يدخل الرقم ولا تفصيله.
              AND NOT EXISTS (SELECT 1 FROM cashier_shifts ms
                              WHERE ms.id = v.shift_id
                                AND ms.status = 'closed'
                                AND ms.review_status = 'pending')
              AND v.branch_id = @branchId
              AND (v.treasury_id = @treasuryId OR v.to_treasury_id = @treasuryId)
              AND (@createdAfter::timestamptz IS NULL OR v.created_at > @createdAfter::timestamptz)
              AND (@createdBefore::timestamptz IS NULL OR v.created_at < @createdBefore::timestamptz)
            ORDER BY v.doc_date, v.created_at, v.doc_no
            """, new { treasuryId, branchId, createdAfter, createdBefore }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// مسودات مصروفات الفرع الحاجزة بنفس شرط الحارس: بلا ربط بشفت،
    /// وداخل الشفت أو بعده استبعاد المحسومة ضمناً في آخر عدّ؛
    /// النافذة للفرق.
    /// </summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        DraftExpenseRowsAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, TreasuryCashAvailability breakdown,
            CancellationToken ct, DateTimeOffset? createdAfter = null, DateTimeOffset? createdBefore = null)
    {
        var openedAt = breakdown.ShiftOpenedAt;
        var countedAt = breakdown.HasOpenShift
            ? null : breakdown.LastCountedAt;
        // نوع صريح للوقت القابل للخلو حتى لا يُرسل بلا منطقة زمنية
        // فينزاح حد العدّ ويعود المحسوم في العدّ إلى التفصيل.
        var parameters = new DynamicParameters();
        parameters.Add("treasuryId", treasuryId);
        parameters.Add("branchId", branchId);
        parameters.Add("openedAt", openedAt, DbType.DateTimeOffset);
        parameters.Add("countedAt", countedAt, DbType.DateTimeOffset);
        parameters.Add("createdAfter", createdAfter, DbType.DateTimeOffset);
        parameters.Add("createdBefore", createdBefore, DbType.DateTimeOffset);
        var rows = await connection.QueryAsync<CashAvailabilityDetailLine>(
            new CommandDefinition("""
            SELECT o.doc_date AS Date,
                   'treasury.cash_check.doc.operating_expense' AS DocumentKey,
                   COALESCE(o.doc_no, '') AS DocumentNo,
                   TRIM(COALESCE(s.name_ar, '') || ' ' ||
                        COALESCE(o.notes, '')) AS Description,
                   '' AS NoteKey,
                   'treasury.cash_check.status.draft' AS StatusKey,
                   -o.total_amount AS Amount
            FROM operating_expenses o
            LEFT JOIN suppliers s ON s.id = o.supplier_id
            WHERE o.treasury_id = @treasuryId AND o.branch_id = @branchId
              AND o.status = 'DRAFT' AND o.shift_id IS NULL
              AND (@countedAt::timestamptz IS NULL
                   OR o.created_at > @countedAt::timestamptz)
              AND (@openedAt::timestamptz IS NULL OR NOT EXISTS (
                    SELECT 1 FROM shift_cash_counts pc
                    JOIN cashier_shifts prev ON prev.id = pc.shift_id
                    WHERE pc.treasury_id = o.treasury_id
                      AND pc.counted_cash IS NOT NULL
                      AND prev.status = 'closed' AND prev.branch_id = o.branch_id
                      AND prev.closed_at >= o.created_at
                      AND prev.closed_at < @openedAt::timestamptz))
              AND (@createdAfter::timestamptz IS NULL OR o.created_at > @createdAfter::timestamptz)
              AND (@createdBefore::timestamptz IS NULL OR o.created_at < @createdBefore::timestamptz)
            ORDER BY o.doc_date, o.created_at, o.doc_no
            """, parameters, cancellationToken: ct));
        return rows.ToList();
    }
}
