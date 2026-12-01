using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class AssetRepository
{
    /// <summary>
    /// كل قراءات العدّاد حتى تاريخ معيّن (تصاعديًا) لحساب بداية المدة والرصيد.
    /// حركة التنفيذ تُنسب إلى **يوم الشفت** الذي تنتمي إليه (opened_at) — فمستند معدّل أُنشئ اليوم
    /// لشفت يوم 29 يظهر يوم 29، وكذلك التنفيذ المسجّل أثناء انتظار المراجعة — ولا إلى تاريخ ترحيلها
    /// أو اعتماد مراجعتها. وبلا شفت (ترحيل فوري) تُستخدم لحظة التسجيل — 0221.
    /// </summary>
    public async Task<IReadOnlyList<AssetMeterReading>> ListReadingsUpToAsync(Guid assetId,
        DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AssetMeterReading>(new CommandDefinition("""
            SELECT r.id AS Id, r.asset_id AS AssetId,
                   COALESCE(sh.opened_at, be.created_at, r.reading_at) AS ReadingAt,
                   r.value AS Value, r.delta AS Delta, r.source AS Source, r.note AS Note
            FROM asset_meter_readings r
            LEFT JOIN booking_execution_lines el ON el.id = r.source_line_id
            LEFT JOIN booking_executions be ON be.id = el.execution_id
            LEFT JOIN cashier_shifts sh ON sh.id = be.shift_id
            WHERE r.asset_id = @assetId
              AND COALESCE(sh.opened_at, be.created_at, r.reading_at) < @to
            ORDER BY COALESCE(sh.opened_at, be.created_at, r.reading_at)
            """, new { assetId, to }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>تسويات العدّاد حتى تاريخ معيّن (تصاعديًا).</summary>
    public async Task<IReadOnlyList<AssetMeterAdjustment>> ListAdjustmentsUpToAsync(Guid assetId,
        DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AssetMeterAdjustment>(new CommandDefinition("""
            SELECT id AS Id, asset_id AS AssetId, adjusted_at AS AdjustedAt, units AS Units,
                   note AS Note, created_at AS CreatedAt
            FROM asset_meter_adjustments
            WHERE asset_id = @assetId AND adjusted_at < @to
            ORDER BY adjusted_at
            """, new { assetId, to }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// استهلاك العدّاد من تنفيذات **مسودة** حتى تاريخ معيّن (تصاعديًا) — 0221: المسودة لا تُنشئ
    /// قراءة عدّاد إلا عند الترحيل، فتُحسب هنا مع المرحّل في كشف المتابعة، وبتاريخ **يوم الشفت**
    /// الذي تنتمي إليه (أو لحظة التسجيل إن لم يكن لها شفت) لا بتاريخ اعتماد المراجعة.
    /// </summary>
    public async Task<IReadOnlyList<AssetMeterDraftUsage>> ListDraftUsagesUpToAsync(Guid assetId,
        DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AssetMeterDraftUsage>(new CommandDefinition("""
            SELECT COALESCE(sh.opened_at, be.created_at) AS At, el.meter_units AS Units,
                   be.doc_no AS DocNo, i.name_ar AS ItemName
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            LEFT JOIN cashier_shifts sh ON sh.id = be.shift_id
            LEFT JOIN items i ON i.id = el.item_id
            WHERE el.metered_asset_id = @assetId
              AND be.status = 'draft' AND NOT be.is_reversed
              AND COALESCE(sh.opened_at, be.created_at) < @to
            ORDER BY COALESCE(sh.opened_at, be.created_at)
            """, new { assetId, to }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> AddAdjustmentAsync(Guid assetId, DateTime adjustedAt, decimal units,
        string? note, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO asset_meter_adjustments (asset_id, adjusted_at, units, note, created_by)
            VALUES (@assetId, @adjustedAt, @units, @note, @userId)
            RETURNING id
            """, new { assetId, adjustedAt, units, note, userId }, cancellationToken: ct));
    }
}
