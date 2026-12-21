using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// عداد جهاز جلسة الموظف (0330) بنفس آلية تنفيذ العميل: الوحدات تدخل مستهلك
/// تقرير الشفت وهي مسودة، وعند اعتماد المراجعة تُنشأ قراءة مرتبطة بالجلسة
/// وتتحدث قيمة العداد الحالية في إدارة الأجهزة. meter_posted_at يمنع تكرار
/// القراءة عند إعادة فتح الشفت واعتماده ثانية، وتعديل الوحدات بعد الترحيل
/// يطبق الفرق فقط بقراءة جديدة موقعة.
/// </summary>
public sealed partial class EmployeeSessionRepository
{
    public async Task<IReadOnlyList<ExecutionMeterAsset>> MeterAssetsAsync(Guid branchId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<ExecutionMeterAsset>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, meter_type AS MeterType,
                   current_meter_value AS CurrentMeterValue
            FROM fixed_assets
            WHERE is_metered AND status = 'ACTIVE' AND branch_id = @branchId
            ORDER BY name_ar
            """, new { branchId }, cancellationToken: ct));
        return rows.ToList();
    }

    private sealed class MeterSessionRow
    {
        public Guid Id { get; set; }
        public Guid AssetId { get; set; }
        public decimal Units { get; set; }
        public string? DocNo { get; set; }
        public string EmployeeName { get; set; } = "";
        public string? ShiftCode { get; set; }
    }

    /// <summary>قراءات عداد جلسات الشفت عند اعتماد المراجعة — مكرر النداء آمن.</summary>
    internal static async Task<int> PostMeterForShiftCoreAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid shiftId, Guid userId, CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<MeterSessionRow>(new CommandDefinition("""
            SELECT es.id AS Id, es.metered_asset_id AS AssetId,
                   es.meter_units AS Units, es.doc_no AS DocNo,
                   CASE WHEN emp.is_senior_management THEN 'موظف إدارة عليا'
                        ELSE es.employee_name END AS EmployeeName,
                   sh.code AS ShiftCode
            FROM employee_sessions es
            LEFT JOIN employees emp ON emp.id = es.employee_id
            LEFT JOIN cashier_shifts sh ON sh.id = es.shift_id
            WHERE es.shift_id = @shiftId AND es.status <> 'cancelled'
              AND es.metered_asset_id IS NOT NULL AND es.meter_units > 0
              AND es.meter_posted_at IS NULL
            ORDER BY es.created_at, es.id
            FOR UPDATE OF es
            """, new { shiftId }, tx, cancellationToken: ct))).ToList();
        foreach (var row in rows)
        {
            var readingId = await ApplyMeterDeltaAsync(connection, tx, row.AssetId,
                row.Units, row.Id, row.DocNo, row.EmployeeName, row.ShiftCode, userId, ct);
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE employee_sessions
                SET meter_reading_id = @readingId, meter_posted_at = now(),
                    meter_posted_by = @userId, updated_at = now()
                WHERE id = @id
                """, new { readingId, userId, id = row.Id }, tx, cancellationToken: ct));
        }
        return rows.Count;
    }

    /// <summary>
    /// فرق وحدات/جهاز جلسة مرحّلة (قراءات الفرق بلا source_line_id حتى لا
    /// تصطدم بقيد تفرد قراءة المصدر، وترتبط بالجلسة في ملاحظتها): عكس الوحدات
    /// من الجهاز القديم وإضافتها
    /// للجديد، أو فرق الوحدات على الجهاز نفسه — بقراءات موقعة مرتبطة بالجلسة.
    /// </summary>
    internal static async Task ApplyPostedMeterChangeAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid sessionId, Guid? oldAssetId, decimal oldUnits,
        Guid? newAssetId, decimal newUnits, string? docNo, string employeeName,
        Guid userId, CancellationToken ct)
    {
        if (oldAssetId == newAssetId)
        {
            var delta = Math.Round(newUnits - oldUnits, 2, MidpointRounding.AwayFromZero);
            if (delta != 0 && newAssetId is { } assetId)
                await ApplyMeterDeltaAsync(connection, tx, assetId, delta, sessionId,
                    docNo, employeeName, null, userId, ct, linkSource: false);
            return;
        }
        if (oldAssetId is { } oldId && oldUnits != 0)
            await ApplyMeterDeltaAsync(connection, tx, oldId, -oldUnits, sessionId,
                docNo, employeeName, null, userId, ct, linkSource: false);
        if (newAssetId is { } newId && newUnits != 0)
            await ApplyMeterDeltaAsync(connection, tx, newId, newUnits, sessionId,
                docNo, employeeName, null, userId, ct, linkSource: false);
    }

    private static async Task<Guid> ApplyMeterDeltaAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid assetId, decimal delta, Guid sessionId,
        string? docNo, string employeeName, string? shiftCode, Guid userId,
        CancellationToken ct, bool linkSource = true)
    {
        var asset = await connection.QuerySingleOrDefaultAsync<(decimal Current,
            bool IsMetered, string Status)>(new CommandDefinition("""
            SELECT current_meter_value AS Current, is_metered AS IsMetered,
                   status AS Status
            FROM fixed_assets WHERE id = @id FOR UPDATE
            """, new { id = assetId }, tx, cancellationToken: ct));
        if (!asset.IsMetered || asset.Status != AssetStatuses.Active)
            throw new ValidationAppException("validation.asset_not_metered");
        var value = Math.Round(asset.Current + delta, 2, MidpointRounding.AwayFromZero);
        if (value < 0) throw new ValidationAppException("validation.meter_value_invalid");
        var note = "جلسة موظف " + (docNo ?? "") + " — " + employeeName +
                   (string.IsNullOrWhiteSpace(shiftCode) ? "" : " — شفت " + shiftCode);
        var readingId = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO asset_meter_readings
                (asset_id, value, delta, source, note, source_line_id, created_by)
            VALUES (@assetId, @value, @delta, 'EMPLOYEE_SESSION', @note, @sessionId, @userId)
            RETURNING id
            """, new { assetId, value, delta, note,
                sessionId = linkSource ? sessionId : (Guid?)null, userId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE fixed_assets
            SET current_meter_value = @value, updated_by = @userId, updated_at = now(),
                version = version + 1
            WHERE id = @id
            """, new { value, userId, id = assetId }, tx, cancellationToken: ct));
        return readingId;
    }
}
