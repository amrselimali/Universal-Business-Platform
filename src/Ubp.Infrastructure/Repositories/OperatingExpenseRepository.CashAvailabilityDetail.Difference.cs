using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// آخر عد نقدي في شفت مقفول وفرقه عن آخر المدة في فحص النقدية
/// المتاحة: الفرق = آخر المدة (رقم حارس الخزينة) ناقص آخر عد نقدي
/// لنفس الخزينة والفرع، وتفصيله مستندات ما بعد العد من مكوّنات
/// الحارس نفسها سطراً سطراً ومجموعها يقفل على الفرق.
/// داخل شفت مفتوح أو بلا شفت بُنيت أول مدته على هذا العد نفسه
/// فالفرق هو حركة ما بعد العد ناقص المسودات الحاجزة، بلا أي سطر
/// موازنة. والحالة الوحيدة الباقية بمعادلة أستاذية مع عدّ سابق هي
/// عدّ بلا وقت إغلاق مسجل، فتفصيلها مستندات مكوّناتها زائد سطر
/// صريح لما قبل العد يقفل المجموع. وبلا عدّ سابق لا رقم ولا فرق:
/// شرطة في العرض.
/// </summary>
public sealed partial class OperatingExpenseRepository
{
    /// <summary>آخر عد نقدي مسجل في شفت مقفول لخزينة داخل فرع.</summary>
    internal sealed class LastCashCount
    {
        public decimal CountedCash { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public string? ShiftCode { get; set; }
        public decimal? ExpectedCash { get; set; }
        public decimal? Variance { get; set; }
    }

    /// <summary>
    /// آخر عد نقدي لنفس الخزينة والفرع وحدهما — الخزينة المشتركة
    /// عدّها في فرع لا يظهر تحت فرع آخر. null إن لا عدّ سابق.
    /// </summary>
    internal static async Task<LastCashCount?> LastCountedCashAsync(
        NpgsqlConnection connection, Guid treasuryId, Guid branchId,
        CancellationToken ct) =>
        await connection.QuerySingleOrDefaultAsync<LastCashCount>(
            new CommandDefinition("""
            SELECT c.counted_cash AS CountedCash, p.closed_at AS ClosedAt,
                   p.code AS ShiftCode, c.expected_cash AS ExpectedCash,
                   c.variance AS Variance
            FROM shift_cash_counts c
            JOIN cashier_shifts p ON p.id = c.shift_id
            WHERE c.treasury_id = @treasuryId AND p.branch_id = @branchId
              AND p.status = 'closed' AND c.counted_cash IS NOT NULL
            ORDER BY p.closed_at DESC NULLS LAST
            LIMIT 1
            """, new { treasuryId, branchId }, cancellationToken: ct));

    /// <summary>
    /// تفصيل آخر عد نقدي أو فرقه عن آخر المدة أو سطر ما قبل العد
    /// داخله؛ null إن لا عدّ سابق (تغيّرت الحالة بعد الفحص).
    /// </summary>
    private static async Task<CashAvailabilityDetail?>
        CountedDifferenceDetailAsync(NpgsqlConnection connection,
            Guid treasuryId, Guid branchId, string componentKey,
            TreasuryCashAvailability breakdown, CashAvailabilityDetail detail,
            CancellationToken ct, bool canViewSenior = false)
    {
        var count = await LastCountedCashAsync(connection, treasuryId,
            branchId, ct);
        if (count is null) return null;
        var difference = Math.Round(breakdown.Available - count.CountedCash,
            2, MidpointRounding.AwayFromZero);

        if (componentKey == CashAvailabilityKeys.LastCounted)
        {
            detail.TitleKey = CashAvailabilityKeys.LastCounted;
            detail.ExpectedAmount = count.CountedCash;
            detail.Lines = new[]
            {
                CountLine(count, count.CountedCash,
                    "treasury.cash_check.counted_note")
            };
            return detail;
        }

        if (componentKey == CashAvailabilityKeys.CountedDifferenceResidual)
        {
            // سطر ما قبل العد لا يوجد إلا حيث لا تبدأ المعادلة من العد.
            if (breakdown.HasOpenShift || count.ClosedAt is not { } closedAt
                || breakdown.Lines.Any(l =>
                    l.LabelKey == "treasury.cash_check.opening_counted"))
                return null;
            var after = await NoShiftComponentRowsAsync(connection, treasuryId,
                branchId, breakdown, closedAt, null, ct);
            detail.TitleKey = CashAvailabilityKeys.CountedDifferenceResidual;
            detail.ExpectedAmount = difference - after.Sum(l => l.Amount);
            var lines = await NoShiftComponentRowsAsync(connection, treasuryId,
                branchId, breakdown, null, closedAt.AddTicks(1), ct);
            lines.Add(CountLine(count, -count.CountedCash,
                "treasury.cash_check.counted_difference_deduct_note"));
            detail.Lines = lines;
            return detail;
        }

        detail.TitleKey = CashAvailabilityKeys.CountedDifference;
        detail.ExpectedAmount = difference;
        detail.Lines = await DifferenceLinesAsync(connection, treasuryId,
            branchId, breakdown, count, difference, ct, canViewSenior);
        return detail;
    }

    /// <summary>مستندات الفرق بعد آخر عد من مكوّنات الحارس نفسها.</summary>
    private static async Task<IReadOnlyList<CashAvailabilityDetailLine>>
        DifferenceLinesAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, TreasuryCashAvailability breakdown,
            LastCashCount count, decimal difference, CancellationToken ct,
            bool canViewSenior = false)
    {
        // شفت مفتوح أول مدته هذا العد نفسه: الفرق حركة ما بعد العد
        // وحدها (ما بين الشفتات والشفت وقيوده والمسودات الحاجزة).
        var openingCounted = breakdown.Lines.SingleOrDefault(l =>
            l.LabelKey == "treasury.cash_check.opening_counted");
        if (breakdown.HasOpenShift && openingCounted is not null
            && openingCounted.Amount == count.CountedCash
            && count.ClosedAt is { } countedAt
            && breakdown.ShiftOpenedAt is { } openedAt && countedAt < openedAt)
        {
            var rows = new List<CashAvailabilityDetailLine>();
            foreach (var key in new[]
                     {
                         "treasury.cash_check.opening_between",
                         "treasury.cash_check.shift_movement",
                         "treasury.cash_check.journal_movement",
                         "treasury.cash_check.draft_expenses"
                     })
                if (breakdown.Lines.Any(l => l.LabelKey == key))
                    rows.AddRange(await ComponentDocumentsAsync(connection,
                        treasuryId, branchId, key, breakdown, ct, canViewSenior));
            return Sorted(rows);
        }

        // بلا شفت مفتوح وأول المدة هذا العد نفسه: الفرق حركة ما بعد
        // العد ناقص مسودات ما بعده الحاجزة، بلا سطر موازنة.
        if (!breakdown.HasOpenShift && openingCounted is not null
            && openingCounted.Amount == count.CountedCash
            && count.ClosedAt is not null)
        {
            var rows = new List<CashAvailabilityDetailLine>();
            foreach (var key in new[]
                     {
                         "treasury.cash_check.after_count_movement",
                         "treasury.cash_check.draft_expenses"
                     })
                if (breakdown.Lines.Any(l => l.LabelKey == key))
                    rows.AddRange(await ComponentDocumentsAsync(connection,
                        treasuryId, branchId, key, breakdown, ct, canViewSenior));
            return Sorted(rows);
        }

        // بلا شفت مفتوح بمعادلة أستاذية (عدّ بلا وقت إغلاق): مستندات
        // مكوّنات الحارس بعد إغلاق شفت العد وسطر صريح لما قبل العد.
        if (!breakdown.HasOpenShift && count.ClosedAt is { } closedAt)
        {
            var after = await NoShiftComponentRowsAsync(connection, treasuryId,
                branchId, breakdown, closedAt, null, ct);
            var residual = difference - after.Sum(l => l.Amount);
            var rows = new List<CashAvailabilityDetailLine>();
            if (residual != 0)
                rows.Add(new CashAvailabilityDetailLine
                {
                    Date = closedAt.DateTime,
                    DocumentKey =
                        CashAvailabilityKeys.CountedDifferenceResidual,
                    DocumentNo = count.ShiftCode ?? "",
                    DescriptionKey =
                        "treasury.cash_check.counted_difference_residual_note",
                    DescriptionArgs = new[]
                    {
                        (count.ExpectedCash ?? 0).ToString("N2"),
                        (count.Variance ?? 0).ToString("N2")
                    },
                    NoteKey = "treasury.cash_check.detail_press_hint",
                    Amount = residual,
                    DrillKey = CashAvailabilityKeys.CountedDifferenceResidual
                });
            rows.AddRange(Sorted(after));
            return rows;
        }

        // حالة لا تبدأ فيها معادلة الحارس من هذا العد (عدّ بلا وقت
        // إغلاق مسجل مثلاً): مكوّنات آخر المدة كلها مستندات، ناقص
        // سطر العد نفسه صريحاً، فيقفل المجموع على الفرق.
        var all = new List<CashAvailabilityDetailLine>
        {
            CountLine(count, -count.CountedCash,
                "treasury.cash_check.counted_difference_deduct_note")
        };
        foreach (var line in breakdown.Lines)
            all.AddRange(await ComponentDocumentsAsync(connection, treasuryId,
                branchId, line.LabelKey, breakdown, ct, canViewSenior));
        return all;
    }

    /// <summary>
    /// مستندات مكوّنات الحارس بلا شفت في نافذة تسجيل واحدة: قيود
    /// مرحّلة ومسودة وسندات بلا قيد ومسودات مصروفات، بنفس شروط
    /// الحارس وإشاراته، مقيدة بوقت إنشاء المستند بعد العد أو قبله.
    /// </summary>
    private static async Task<List<CashAvailabilityDetailLine>>
        NoShiftComponentRowsAsync(NpgsqlConnection connection, Guid treasuryId,
            Guid branchId, TreasuryCashAvailability breakdown,
            DateTimeOffset? createdAfter, DateTimeOffset? createdBefore,
            CancellationToken ct)
    {
        var rows = new List<CashAvailabilityDetailLine>();
        rows.AddRange(await JournalRowsAsync(connection, treasuryId, branchId,
            "posted", createdAfter, createdBefore, false, ct));
        rows.AddRange(await JournalRowsAsync(connection, treasuryId, branchId,
            "draft", createdAfter, createdBefore, false, ct));
        rows.AddRange(await NoShiftVoucherRowsAsync(connection, treasuryId,
            branchId, ct, createdAfter, createdBefore));
        rows.AddRange(await DraftExpenseRowsAsync(connection, treasuryId,
            branchId, breakdown, ct, createdAfter, createdBefore));
        return Sorted(rows);
    }

    /// <summary>سطر عدّ الشفت المقفول بتاريخه وكوده ومتوقعه وفرقه.</summary>
    private static CashAvailabilityDetailLine CountLine(LastCashCount count,
        decimal amount, string descriptionKey) => new()
    {
        Date = count.ClosedAt?.DateTime,
        DocumentKey = "treasury.cash_check.doc.shift_count",
        DocumentNo = count.ShiftCode ?? "",
        DescriptionKey = descriptionKey,
        DescriptionArgs = new[]
        {
            (count.ExpectedCash ?? 0).ToString("N2"),
            (count.Variance ?? 0).ToString("N2")
        },
        Amount = amount
    };

    private static List<CashAvailabilityDetailLine> Sorted(
        List<CashAvailabilityDetailLine> rows) =>
        rows.OrderBy(r => r.Date).ThenBy(r => r.DocumentNo).ToList();
}
