using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public partial interface ITreasuryRepository
{
    /// <summary>متابعة عدادات الأجهزة (أصول ثابتة لها عداد) خلال فترة.</summary>
    Task<IReadOnlyList<AssetMeterMonitorRow>> ListAssetMetersAsync(Guid branchId, DateTime from,
        DateTime to, CancellationToken ct = default);
    /// <summary>تحليل الفرق بالأيام لجهاز واحد.</summary>
    Task<AssetMeterDetail?> GetAssetMeterDetailAsync(Guid assetId, Guid branchId, DateTime from,
        DateTime to, CancellationToken ct = default);
}

/// <summary>
/// متابعة عدادات الأجهزة المكوَّدة في الأصول الثابتة (0229): القراءة الافتتاحية + وحدات
/// التنفيذات المسجَّلة مقابل آخر قراءة فعلية، وتفكيك الفرق يومًا بيوم.
/// </summary>
public sealed partial class TreasuryRepository
{
    public async Task<IReadOnlyList<AssetMeterMonitorRow>> ListAssetMetersAsync(Guid branchId,
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await ListAssetMetersAsync(connection, branchId, from.Date, to.Date, ct);
    }

    private static async Task<IReadOnlyList<AssetMeterMonitorRow>> ListAssetMetersAsync(
        NpgsqlConnection connection, Guid branchId, DateTime from, DateTime to,
        CancellationToken ct) =>
        (await connection.QueryAsync<AssetMeterMonitorRow>(new CommandDefinition("""
            SELECT fa.id AS AssetId, fa.code AS Code, fa.name_ar AS NameAr,
                   fa.meter_type AS MeterType,
                   -- أول المدة = آخر قراءة فعلية قبل بداية الفترة
                   COALESCE((SELECT r.value FROM asset_meter_readings r
                             WHERE r.asset_id = fa.id AND r.source = 'MANUAL'
                               AND r.created_at < @from
                             ORDER BY r.created_at DESC, r.value DESC LIMIT 1), 0) AS Opening,
                   -- الحركات المسجلة = وحدات العدّاد في تنفيذات الفترة (غير الملغاة)
                   COALESCE((SELECT SUM(el.meter_units)
                             FROM booking_execution_lines el
                             JOIN booking_executions be ON be.id = el.execution_id
                             WHERE el.metered_asset_id = fa.id AND be.branch_id = @branchId
                               AND be.status <> 'cancelled'
                               AND be.execution_date BETWEEN @from AND @to), 0) AS Consumed,
                   -- القراءة الفعلية = آخر قراءة يدوية حتى نهاية الفترة
                   COALESCE((SELECT r.value FROM asset_meter_readings r
                             WHERE r.asset_id = fa.id AND r.source = 'MANUAL'
                               AND r.created_at::date <= @to
                             ORDER BY r.created_at DESC, r.value DESC LIMIT 1), 0) AS Actual,
                   (SELECT MAX(r.created_at) FROM asset_meter_readings r
                    WHERE r.asset_id = fa.id AND r.source = 'MANUAL'
                      AND r.created_at::date <= @to) AS LastReadingAt,
                   (SELECT count(*)::int FROM asset_meter_readings r
                    WHERE r.asset_id = fa.id AND r.source = 'MANUAL'
                      AND r.created_at::date BETWEEN @from AND @to) AS Readings
            FROM fixed_assets fa
            WHERE fa.branch_id = @branchId AND fa.is_metered AND fa.status <> 'DISPOSED'
            ORDER BY fa.code
            """, new { branchId, from, to }, cancellationToken: ct))).ToList();

    public async Task<AssetMeterDetail?> GetAssetMeterDetailAsync(Guid assetId, Guid branchId,
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var row = (await ListAssetMetersAsync(connection, branchId, from.Date, to.Date, ct))
            .FirstOrDefault(x => x.AssetId == assetId);
        if (row is null) return null;

        var consumed = (await connection.QueryAsync<(DateTime Day, decimal Units)>(
            new CommandDefinition("""
            SELECT be.execution_date::timestamp AS Day, ROUND(SUM(el.meter_units), 2) AS Units
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            WHERE el.metered_asset_id = @assetId AND be.branch_id = @branchId
              AND be.status <> 'cancelled'
              AND be.execution_date BETWEEN @from AND @to
            GROUP BY be.execution_date
            ORDER BY be.execution_date
            """, new { assetId, branchId, from = from.Date, to = to.Date },
            cancellationToken: ct))).ToList();

        // آخر قراءة يدوية في كل يوم (مع عدد القراءات في اليوم).
        var readings = (await connection.QueryAsync<(DateTime Day, decimal Value, int Count)>(
            new CommandDefinition("""
            SELECT DISTINCT ON (r.created_at::date)
                   r.created_at::date::timestamp AS Day, ROUND(r.value, 2) AS Value,
                   (SELECT count(*)::int FROM asset_meter_readings r2
                    WHERE r2.asset_id = r.asset_id AND r2.source = 'MANUAL'
                      AND r2.created_at::date = r.created_at::date) AS Count
            FROM asset_meter_readings r
            WHERE r.asset_id = @assetId AND r.source = 'MANUAL'
              AND r.created_at::date BETWEEN @from AND @to
            ORDER BY r.created_at::date, r.created_at DESC, r.value DESC
            """, new { assetId, from = from.Date, to = to.Date }, cancellationToken: ct))).ToList();

        var days = new List<AssetMeterDailyRow>();
        var cumulative = row.Opening;
        var dates = consumed.Select(x => x.Day.Date).Union(readings.Select(x => x.Day.Date))
            .OrderBy(d => d);
        foreach (var date in dates)
        {
            var dayUnits = consumed.Where(x => x.Day.Date == date).Sum(x => x.Units);
            cumulative = Math.Round(cumulative + dayUnits, 2, MidpointRounding.AwayFromZero);
            var reading = readings.FirstOrDefault(x => x.Day.Date == date);
            days.Add(new AssetMeterDailyRow
            {
                Date = date,
                Consumed = Math.Round(dayUnits, 2, MidpointRounding.AwayFromZero),
                Expected = cumulative,
                Actual = reading.Count > 0 ? reading.Value : null,
                Variance = reading.Count > 0
                    ? Math.Round(reading.Value - cumulative, 2, MidpointRounding.AwayFromZero)
                    : null,
                Readings = reading.Count
            });
        }

        return new AssetMeterDetail { Row = row, Days = days };
    }
}
