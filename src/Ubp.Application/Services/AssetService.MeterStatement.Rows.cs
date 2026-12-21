using Ubp.Core.Models;

namespace Ubp.Application.Services;

public sealed partial class AssetService
{
    private static (DateTime Start, DateTime End) ResolveRange(string mode, DateTime from,
        DateTime? to)
    {
        var start = from.Date;
        var last = (to ?? from).Date;

        return mode switch
        {
            MeterStatementModes.Month => (
                new DateTime(start.Year, start.Month, 1),
                new DateTime(last.Year, last.Month, 1).AddMonths(1)),
            MeterStatementModes.SingleDay => (start, start.AddDays(1)),
            _ => start <= last ? (start, last.AddDays(1)) : (last, start.AddDays(1))
        };
    }

    private static List<AssetMeterStatementRow> BuildRows(string mode, DateTime start,
        DateTime end, IReadOnlyList<AssetMeterReading> readings,
        IReadOnlyList<AssetMeterAdjustment> adjustments,
        IReadOnlyList<AssetMeterDraftUsage> drafts)
    {
        var rows = new List<AssetMeterStatementRow>();
        var cursor = start;
        // بداية المدة لأول فترة = آخر قراءة قبلها + مسوداتها + تسوياتها، ثم تتسلسل: بداية كل
        // فترة = رصيد نهاية الفترة السابقة (وليس آخر قيمة قراءة) حتى يقرأ الكشف متصلًا — 0221.
        var opening = BalanceBefore(start, readings, adjustments, drafts);
        while (cursor < end)
        {
            var bucketEnd = mode == MeterStatementModes.Month
                ? cursor.AddMonths(1)
                : cursor.AddDays(1);
            if (bucketEnd > end) bucketEnd = end;

            // المستهلك = حركات القراءات + استهلاك التنفيذات المسودة (لم تُرحَّل) — 0221.
            var consumed = readings
                .Where(r => InRange(r.ReadingAt, cursor, bucketEnd))
                .Sum(r => r.Delta)
                + drafts.Where(d => InRange(d.At, cursor, bucketEnd)).Sum(d => d.Units);
            var bucket = adjustments
                .Where(a => InRange(a.AdjustedAt, cursor, bucketEnd))
                .ToList();
            var notes = string.Join("؛ ", bucket
                .Where(a => !string.IsNullOrWhiteSpace(a.Note))
                .Select(a => $"{a.Units:+0.##;-0.##}: {a.Note}"));

            // آخر قراءة فعلية (يدوية) داخل الفترة — غير محسوبة — وافتراضيها صفر.
            var actual = readings
                .Where(r => r.Source == MeterSources.Manual &&
                            InRange(r.ReadingAt, cursor, bucketEnd))
                .OrderBy(r => r.ReadingAt)
                .LastOrDefault()?.Value ?? 0m;

            rows.Add(new AssetMeterStatementRow
            {
                Period = mode == MeterStatementModes.Month
                    ? cursor.ToString("yyyy-MM")
                    : cursor.ToString("yyyy-MM-dd"),
                Start = cursor, End = bucketEnd,
                Opening = opening,
                Consumed = Math.Round(consumed, 2, MidpointRounding.AwayFromZero),
                Adjustments = Math.Round(bucket.Sum(a => a.Units), 2,
                    MidpointRounding.AwayFromZero),
                ActualReading = Math.Round(actual, 2, MidpointRounding.AwayFromZero),
                AdjustmentNotes = notes.Length == 0 ? null : notes
            });

            // رصيد نهاية الفترة = بدايتها + المستهلك + التسويات ⇒ بداية الفترة التالية.
            opening = rows[^1].Closing;
            cursor = bucketEnd;
        }
        return rows;
    }

    private static List<AssetMeterMovement> BuildMovements(DateTime start, DateTime end,
        IReadOnlyList<AssetMeterReading> readings, IReadOnlyList<AssetMeterAdjustment> adjustments,
        IReadOnlyList<AssetMeterDraftUsage> drafts)
    {
        var movements = new List<AssetMeterMovement>();
        movements.AddRange(readings.Where(r => InRange(r.ReadingAt, start, end))
            .Select(r => new AssetMeterMovement
            {
                Kind = "READING", At = r.ReadingAt, Value = r.Value, Units = r.Delta,
                Source = r.Source, Note = r.Note
            }));
        movements.AddRange(adjustments.Where(a => InRange(a.AdjustedAt, start, end))
            .Select(a => new AssetMeterMovement
            {
                Kind = "ADJUSTMENT", At = a.AdjustedAt, Value = 0, Units = a.Units,
                Source = "ADJUSTMENT", Note = a.Note
            }));
        // استهلاك تنفيذات مسودة داخل الفترة (لم تُرحَّل بعد، فلا قراءة عدّاد لها) — 0221.
        movements.AddRange(drafts.Where(d => InRange(d.At, start, end))
            .Select(d => new AssetMeterMovement
            {
                Kind = "DRAFT", At = d.At, Value = 0, Units = d.Units, Source = d.Source,
                Note = string.Join(" — ", new[]
                    {
                        d.Source == "EMPLOYEE_SESSION" ? "جلسة موظف" : null,
                        d.DocNo, d.EmployeeName, d.ItemName,
                        string.IsNullOrWhiteSpace(d.ShiftCode) ? null : "شفت " + d.ShiftCode
                    }.Where(s => !string.IsNullOrWhiteSpace(s)))
            }));
        return movements.OrderBy(m => m.At).ToList();
    }

    private static bool InRange(DateTimeOffset at, DateTime start, DateTime end)
    {
        var local = at.ToLocalTime().DateTime;
        return local >= start && local < end;
    }

    /// <summary>
    /// رصيد بداية الفترة = آخر قراءة قبلها + استهلاك التنفيذات المسودة قبلها + مجموع التسويات قبلها.
    /// المسودة لا تُنشئ قراءة عدّاد (تُنشئها عند الترحيل)، فتُضاف هنا حتى يتسلسل الرصيد بين الفترات
    /// ولا يظهر استهلاكها ضائعًا — 0221.
    /// </summary>
    private static decimal BalanceBefore(DateTime at, IReadOnlyList<AssetMeterReading> readings,
        IReadOnlyList<AssetMeterAdjustment> adjustments,
        IReadOnlyList<AssetMeterDraftUsage> drafts)
    {
        var lastReading = readings
            .Where(r => r.ReadingAt.ToLocalTime().DateTime < at)
            .OrderBy(r => r.ReadingAt)
            .LastOrDefault();
        var opening = lastReading?.Value ?? 0m;
        var pending = drafts
            .Where(d => d.At.ToLocalTime().DateTime < at)
            .Sum(d => d.Units);
        var before = adjustments
            .Where(a => a.AdjustedAt.ToLocalTime().DateTime < at)
            .Sum(a => a.Units);
        return Math.Round(opening + pending + before, 2, MidpointRounding.AwayFromZero);
    }
}
