using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>دفعات استيراد البصمة وإلغاء الأحداث (0292).</summary>
public sealed partial class AttendanceDeviceRepository
{
    public async Task<Guid> CreateImportBatchAsync(AttendanceImportBatch batch,
        Guid? createdBy, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO attendance_import_batches
                (id, device_id, source, file_name, status, created_by)
            VALUES (@Id, @DeviceId, @Source, @FileName, 'active', @CreatedBy)
            RETURNING id
            """, new { batch.Id, batch.DeviceId, batch.Source, batch.FileName, CreatedBy = createdBy },
            cancellationToken: ct));
    }

    public async Task FinishImportBatchAsync(Guid batchId, int accepted, int rejected,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE attendance_import_batches
            SET accepted_count = @accepted, rejected_count = @rejected
            WHERE id = @batchId
            """, new { batchId, accepted, rejected }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AttendanceImportBatch>> ListRecentImportBatchesAsync(
        Guid? deviceId = null, int limit = 20, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AttendanceImportBatch>(new CommandDefinition("""
            SELECT b.id AS Id, b.device_id AS DeviceId, d.code AS DeviceCode,
                   d.name AS DeviceName, b.source AS Source, b.file_name AS FileName,
                   b.status AS Status, b.accepted_count AS AcceptedCount,
                   b.rejected_count AS RejectedCount, b.created_at AS CreatedAt,
                   b.cancelled_at AS CancelledAt, b.cancel_reason AS CancelReason
            FROM attendance_import_batches b
            JOIN attendance_devices d ON d.id = b.device_id
            WHERE (@deviceId::uuid IS NULL OR b.device_id = @deviceId)
            ORDER BY b.created_at DESC
            LIMIT @limit
            """, new { deviceId, limit }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<AttendanceImportBatch?> GetImportBatchAsync(Guid batchId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<AttendanceImportBatch>(
            new CommandDefinition("""
                SELECT b.id AS Id, b.device_id AS DeviceId, d.code AS DeviceCode,
                       d.name AS DeviceName, b.source AS Source, b.file_name AS FileName,
                       b.status AS Status, b.accepted_count AS AcceptedCount,
                       b.rejected_count AS RejectedCount, b.created_at AS CreatedAt,
                       b.cancelled_at AS CancelledAt, b.cancel_reason AS CancelReason
                FROM attendance_import_batches b
                JOIN attendance_devices d ON d.id = b.device_id
                WHERE b.id = @batchId
                """, new { batchId }, cancellationToken: ct));
    }

    /// <summary>أيام الموظفين المتأثرة بأحداث مقبولة في دفعة (قبل إلغائها).</summary>
    public async Task<IReadOnlyList<(Guid EmployeeId, DateOnly WorkDate)>>
        ListBatchAffectedDaysAsync(Guid batchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<(Guid, DateOnly)>(new CommandDefinition("""
            SELECT DISTINCT employee_id, work_date
            FROM attendance_ingest_log
            WHERE import_batch_id = @batchId AND status = 'accepted'
              AND employee_id IS NOT NULL
            """, new { batchId }, cancellationToken: ct));
        return rows.Select(r => (r.Item1, r.Item2)).ToList();
    }

    /// <summary>يلغي الدفعة وأحداثها المقبولة (حالة cancelled، بلا حذف فعلي).</summary>
    public async Task<int> CancelImportBatchAsync(Guid batchId, Guid userId, string reason,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var batch = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE attendance_import_batches
            SET status = 'cancelled', cancelled_by = @userId,
                cancelled_at = now(), cancel_reason = @reason
            WHERE id = @batchId AND status = 'active'
            """, new { batchId, userId, reason }, tx, cancellationToken: ct));
        if (batch == 0) { await tx.RollbackAsync(ct); return 0; }
        var events = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE attendance_ingest_log
            SET status = 'cancelled', reason = 'cancelled_import',
                cancelled_by = @userId, cancelled_at = now(), cancel_reason = @reason
            WHERE import_batch_id = @batchId AND status = 'accepted'
            """, new { batchId, userId, reason }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return events;
    }

    /// <summary>بصمات موظف في يوم (مقبولة فقط) لعرضها وحذف واحدة منها.</summary>
    public async Task<IReadOnlyList<AttendanceIngestLogRow>> ListDayPunchesAsync(
        Guid employeeId, DateOnly workDate, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AttendanceIngestLogRow>(new CommandDefinition("""
            SELECT id AS Id, device_id AS DeviceId,
                   device_employee_code AS DeviceEmployeeCode, employee_id AS EmployeeId,
                   event_timestamp AS EventTimestamp, event_local_time AS EventLocalTime,
                   work_date AS WorkDate, direction AS Direction,
                   device_record_no AS DeviceRecordNo, status AS Status, reason AS Reason,
                   received_at AS ReceivedAt, import_batch_id AS ImportBatchId
            FROM attendance_ingest_log
            WHERE employee_id = @employeeId AND work_date = @workDate AND status = 'accepted'
            ORDER BY event_timestamp
            """, new { employeeId, workDate }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>يلغي بصمة واحدة مقبولة؛ يعيد صفها قبل الإلغاء أو null.</summary>
    public async Task<AttendanceIngestLogRow?> CancelPunchAsync(Guid punchId, Guid userId,
        string reason, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<AttendanceIngestLogRow>(
            new CommandDefinition("""
                UPDATE attendance_ingest_log
                SET status = 'cancelled', reason = 'cancelled_punch',
                    cancelled_by = @userId, cancelled_at = now(), cancel_reason = @reason
                WHERE id = @punchId AND status = 'accepted'
                RETURNING id AS Id, device_id AS DeviceId,
                    device_employee_code AS DeviceEmployeeCode, employee_id AS EmployeeId,
                    event_timestamp AS EventTimestamp, event_local_time AS EventLocalTime,
                    work_date AS WorkDate, direction AS Direction,
                    device_record_no AS DeviceRecordNo, status AS Status, reason AS Reason,
                    received_at AS ReceivedAt, import_batch_id AS ImportBatchId
                """, new { punchId, userId, reason }, cancellationToken: ct));
    }

    /// <summary>يلغي كل بصمات موظف في يوم؛ يعيد عددها.</summary>
    public async Task<int> CancelDayPunchesAsync(Guid employeeId, DateOnly workDate,
        Guid userId, string reason, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE attendance_ingest_log
            SET status = 'cancelled', reason = 'cancelled_day',
                cancelled_by = @userId, cancelled_at = now(), cancel_reason = @reason
            WHERE employee_id = @employeeId AND work_date = @workDate AND status = 'accepted'
            """, new { employeeId, workDate, userId, reason }, cancellationToken: ct));
    }
}
