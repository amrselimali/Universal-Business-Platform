using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public partial interface ITreasuryRepository
{
    /// <summary>متابعة عدادات الأجهزة (أصول ثابتة لها عداد) — بدون فرع = كل الفروع.</summary>
    Task<IReadOnlyList<AssetMeterMonitorRow>> ListAssetMetersAsync(Guid? branchId, DateTime from,
        DateTime to, CancellationToken ct = default);
    /// <summary>تحليل الفرق بالأيام لجهاز واحد.</summary>
    Task<AssetMeterDetail?> GetAssetMeterDetailAsync(Guid assetId, Guid? branchId, DateTime from,
        DateTime to, CancellationToken ct = default);
}

/// <summary>
/// متابعة عدادات الأجهزة (0229) بنفس منطق شاشة «متابعة العدّاد»:
/// بداية المدة = آخر قراءة قبل الفترة + مسوداتها + تسوياتها؛ المستهلك = حركات القراءات
/// (delta) + وحدات التنفيذات المسودة؛ التسويات = حسابات التسوية؛ المتوقع = الرصيد.
/// </summary>
public sealed partial class TreasuryRepository
{
    private sealed record MeterReadingRow(Guid AssetId, DateTime At, decimal Value,
        decimal Delta, string Source);
    private sealed record MeterAdjustmentRow(Guid AssetId, DateTime At, decimal Units);
    private sealed record MeterDraftRow(Guid AssetId, DateTime At, decimal Units);

    public async Task<IReadOnlyList<AssetMeterMonitorRow>> ListAssetMetersAsync(
        Guid? branchId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var assets = (await connection.QueryAsync<AssetMeterMonitorRow>(new CommandDefinition("""
            SELECT fa.id AS AssetId, fa.branch_id AS BranchId, b.name_ar AS BranchName,
                   fa.code AS Code, fa.name_ar AS NameAr, fa.meter_type AS MeterType
            FROM fixed_assets fa
            LEFT JOIN branches b ON b.id = fa.branch_id
            WHERE (@branchId::uuid IS NULL OR fa.branch_id = @branchId::uuid)
              AND fa.is_metered AND fa.status <> 'DISPOSED'
            ORDER BY fa.code
            """, new { branchId }, cancellationToken: ct))).ToList();
        if (assets.Count == 0) return assets;

        var ids = assets.Select(a => a.AssetId).ToArray();
        var start = from.Date;
        var end = to.Date.AddDays(1);
        var readings = await LoadMeterReadingsAsync(connection, ids, end, ct);
        var adjustments = await LoadMeterAdjustmentsAsync(connection, ids, end, ct);
        var drafts = await LoadMeterDraftsAsync(connection, ids, end, ct);

        foreach (var asset in assets)
        {
            var assetReadings = readings.Where(x => x.AssetId == asset.AssetId).ToList();
            var assetAdjustments = adjustments.Where(x => x.AssetId == asset.AssetId).ToList();
            var assetDrafts = drafts.Where(x => x.AssetId == asset.AssetId).ToList();

            asset.Opening = MeterOpening(assetReadings, assetAdjustments, assetDrafts, start);
            asset.Consumed = MeterConsumed(assetReadings, assetDrafts, start, end);
            asset.Adjustments = MeterAdjustments(assetAdjustments, start, end);
            var actuals = assetReadings
                .Where(x => x.Source == "MANUAL" && MeterInRange(x.At, start, end))
                .OrderBy(x => x.At).ToList();
            asset.Actual = actuals.Count > 0 ? actuals[^1].Value : 0m;
            asset.LastReadingAt = actuals.Count > 0 ? new DateTimeOffset(actuals[^1].At) : null;
            asset.Readings = actuals.Count;
        }
        return assets;
    }

    public async Task<AssetMeterDetail?> GetAssetMeterDetailAsync(Guid assetId, Guid? branchId,
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        var rows = await ListAssetMetersAsync(branchId, from, to, ct);
        var row = rows.FirstOrDefault(x => x.AssetId == assetId);
        if (row is null) return null;

        await using var connection = await _factory.OpenAsync(ct);
        var start = from.Date;
        var end = to.Date.AddDays(1);
        var ids = new[] { assetId };
        var readings = await LoadMeterReadingsAsync(connection, ids, end, ct);
        var adjustments = await LoadMeterAdjustmentsAsync(connection, ids, end, ct);
        var drafts = await LoadMeterDraftsAsync(connection, ids, end, ct);

        var days = new List<AssetMeterDailyRow>();
        var opening = MeterOpening(readings, adjustments, drafts, start);
        for (var day = start; day < end; day = day.AddDays(1))
        {
            var dayEnd = day.AddDays(1);
            var consumed = MeterConsumed(readings, drafts, day, dayEnd);
            var dayAdjustments = MeterAdjustments(adjustments, day, dayEnd);
            var actuals = readings
                .Where(x => x.Source == "MANUAL" && MeterInRange(x.At, day, dayEnd))
                .OrderBy(x => x.At).ToList();
            var expected = Math.Round(opening + consumed + dayAdjustments, 2,
                MidpointRounding.AwayFromZero);
            if (consumed != 0 || dayAdjustments != 0 || actuals.Count > 0)
                days.Add(new AssetMeterDailyRow
                {
                    Date = day, Opening = opening, Consumed = consumed,
                    Adjustments = dayAdjustments,
                    Actual = actuals.Count > 0 ? actuals[^1].Value : null,
                    Difference = actuals.Count > 0
                        ? Math.Round(actuals[^1].Value - expected, 2,
                            MidpointRounding.AwayFromZero)
                        : null,
                    Readings = actuals.Count
                });
            opening = expected;
        }
        return new AssetMeterDetail { Row = row, Days = days };
    }

    private static bool MeterInRange(DateTime at, DateTime start, DateTime end)
    {
        var local = at.ToLocalTime();
        return local >= start && local < end;
    }

    /// <summary>بداية المدة = آخر قراءة قبل الفترة + مسوداتها + تسوياتها (نفس منطق الكشف).</summary>
    private static decimal MeterOpening(IReadOnlyList<MeterReadingRow> readings,
        IReadOnlyList<MeterAdjustmentRow> adjustments, IReadOnlyList<MeterDraftRow> drafts,
        DateTime start)
    {
        var lastReading = readings
            .Where(x => x.At.ToLocalTime() < start)
            .OrderBy(x => x.At).LastOrDefault();
        var pending = drafts.Where(x => x.At.ToLocalTime() < start).Sum(x => x.Units);
        var before = adjustments.Where(x => x.At.ToLocalTime() < start).Sum(x => x.Units);
        return Math.Round((lastReading?.Value ?? 0m) + pending + before, 2,
            MidpointRounding.AwayFromZero);
    }

    /// <summary>المستهلك = حركات القراءات (delta) + استهلاك التنفيذات المسودة داخل الفترة.</summary>
    private static decimal MeterConsumed(IReadOnlyList<MeterReadingRow> readings,
        IReadOnlyList<MeterDraftRow> drafts, DateTime start, DateTime end) =>
        Math.Round(readings.Where(x => MeterInRange(x.At, start, end)).Sum(x => x.Delta)
                   + drafts.Where(x => MeterInRange(x.At, start, end)).Sum(x => x.Units),
            2, MidpointRounding.AwayFromZero);

    private static decimal MeterAdjustments(IReadOnlyList<MeterAdjustmentRow> adjustments,
        DateTime start, DateTime end) =>
        Math.Round(adjustments.Where(x => MeterInRange(x.At, start, end)).Sum(x => x.Units), 2,
            MidpointRounding.AwayFromZero);

    private static async Task<IReadOnlyList<MeterReadingRow>> LoadMeterReadingsAsync(
        NpgsqlConnection connection, Guid[] assetIds, DateTime end, CancellationToken ct) =>
        (await connection.QueryAsync<MeterReadingRow>(new CommandDefinition("""
            SELECT r.asset_id AS AssetId,
                   COALESCE(sh.opened_at, esh.opened_at, be.created_at, es.created_at,
                            r.reading_at) AS At,
                   r.value AS Value, r.delta AS Delta, r.source AS Source
            FROM asset_meter_readings r
            LEFT JOIN booking_execution_lines el ON el.id = r.source_line_id
            LEFT JOIN booking_executions be ON be.id = el.execution_id
            LEFT JOIN cashier_shifts sh ON sh.id = be.shift_id
            LEFT JOIN employee_sessions es ON es.id = r.source_line_id
            LEFT JOIN cashier_shifts esh ON esh.id = es.shift_id
            WHERE r.asset_id = ANY(@assetIds)
              AND COALESCE(sh.opened_at, esh.opened_at, be.created_at, es.created_at,
                           r.reading_at) < @end
            ORDER BY COALESCE(sh.opened_at, esh.opened_at, be.created_at, es.created_at,
                              r.reading_at)
            """, new { assetIds, end }, cancellationToken: ct))).ToList();

    private static async Task<IReadOnlyList<MeterAdjustmentRow>> LoadMeterAdjustmentsAsync(
        NpgsqlConnection connection, Guid[] assetIds, DateTime end, CancellationToken ct) =>
        (await connection.QueryAsync<MeterAdjustmentRow>(new CommandDefinition("""
            SELECT asset_id AS AssetId, adjusted_at AS At, units AS Units
            FROM asset_meter_adjustments
            WHERE asset_id = ANY(@assetIds) AND adjusted_at < @end
            ORDER BY adjusted_at
            """, new { assetIds, end }, cancellationToken: ct))).ToList();

    private static async Task<IReadOnlyList<MeterDraftRow>> LoadMeterDraftsAsync(
        NpgsqlConnection connection, Guid[] assetIds, DateTime end, CancellationToken ct) =>
        (await connection.QueryAsync<MeterDraftRow>(new CommandDefinition("""
            SELECT el.metered_asset_id AS AssetId,
                   COALESCE(sh.opened_at, be.created_at) AS At, el.meter_units AS Units
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            LEFT JOIN cashier_shifts sh ON sh.id = be.shift_id
            WHERE el.metered_asset_id = ANY(@assetIds)
              AND be.status = 'draft' AND NOT be.is_reversed
              AND COALESCE(sh.opened_at, be.created_at) < @end
            UNION ALL
            SELECT es.metered_asset_id AS AssetId,
                   COALESCE(sh.opened_at, es.created_at) AS At, es.meter_units AS Units
            FROM employee_sessions es
            LEFT JOIN cashier_shifts sh ON sh.id = es.shift_id
            WHERE es.metered_asset_id = ANY(@assetIds) AND es.status <> 'cancelled'
              AND es.meter_posted_at IS NULL
              AND COALESCE(sh.opened_at, es.created_at) < @end
            ORDER BY 2
            """, new { assetIds, end }, cancellationToken: ct))).ToList();
}
