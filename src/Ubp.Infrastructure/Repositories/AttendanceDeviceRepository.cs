using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IAttendanceDeviceRepository
{
    Task<IReadOnlyList<AttendanceDevice>> ListDevicesAsync(CancellationToken ct = default);
    Task<AttendanceDevice?> GetDeviceByApiKeyHashAsync(string apiKeyHash, CancellationToken ct = default);
    Task<Guid> CreateDeviceAsync(AttendanceDevice device, Guid? createdBy, CancellationToken ct = default);
    Task<bool> SetDeviceActiveAsync(Guid deviceId, bool isActive, CancellationToken ct = default);
    Task<IReadOnlyList<AttendanceDeviceEmployeeCode>> ListMappingsAsync(Guid deviceId, CancellationToken ct = default);
    Task UpsertMappingAsync(Guid deviceId, string deviceEmployeeCode, Guid employeeId, Guid? createdBy, CancellationToken ct = default);
    Task<Guid?> ResolveEmployeeAsync(Guid deviceId, string deviceEmployeeCode, CancellationToken ct = default);
    Task<bool> HasAcceptedEventAsync(Guid deviceId, string deviceEmployeeCode, DateTimeOffset eventTimestamp, string direction, CancellationToken ct = default);
    /// <summary>يُدخل سطر استقبال مقبول؛ يعيد false إن كان مكرراً (القيد الفريد الجزئي).</summary>
    Task<bool> TryInsertAcceptedLogAsync(AttendanceIngestLogRow row, CancellationToken ct = default);
    Task InsertRejectedLogAsync(AttendanceIngestLogRow row, CancellationToken ct = default);
    Task<IReadOnlyList<AcceptedAttendanceEvent>> ListAcceptedEventsAsync(Guid employeeId, DateOnly workDate, CancellationToken ct = default);
    Task<IReadOnlyList<AttendanceIngestLogRow>> ListRecentIngestLogAsync(Guid deviceId, int limit = 50, CancellationToken ct = default);

    // -- مزامنة السحب + ملفات تعريف الاستيراد (0255) --
    Task<AttendanceDevice?> GetDeviceAsync(Guid deviceId, CancellationToken ct = default);
    Task<AttendanceDeviceSyncSettings?> GetSyncSettingsAsync(Guid deviceId, CancellationToken ct = default);
    Task UpsertSyncSettingsAsync(AttendanceDeviceSyncSettings settings, Guid? updatedBy, CancellationToken ct = default);
    Task<IReadOnlyList<AttendanceDeviceSyncSettings>> ListEnabledSyncSettingsAsync(CancellationToken ct = default);
    Task UpdateSyncSettingsLastRunAsync(Guid deviceId, string status, string? message, int accepted, int rejected, CancellationToken ct = default);
    Task<Guid> InsertSyncRunAsync(AttendanceSyncRun run, CancellationToken ct = default);
    Task FinishSyncRunAsync(Guid runId, string status, string? message, int accepted, int rejected, CancellationToken ct = default);
    Task<IReadOnlyList<AttendanceSyncRun>> ListRecentSyncRunsAsync(Guid deviceId, int limit = 20, CancellationToken ct = default);
    Task<IReadOnlyList<AttendanceImportProfile>> ListImportProfilesAsync(Guid deviceId, CancellationToken ct = default);
    Task UpsertImportProfileAsync(AttendanceImportProfile profile, Guid? createdBy, CancellationToken ct = default);
}

public sealed class AttendanceDeviceRepository : IAttendanceDeviceRepository
{
    private readonly IDbConnectionFactory _factory;
    public AttendanceDeviceRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<IReadOnlyList<AttendanceDevice>> ListDevicesAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AttendanceDevice>(new CommandDefinition("""
            SELECT d.id AS Id, d.code AS Code, d.name AS Name, d.branch_id AS BranchId,
                b.name_ar AS BranchName, d.api_key_hash AS ApiKeyHash, d.is_active AS IsActive,
                d.created_at AS CreatedAt
            FROM attendance_devices d
            LEFT JOIN branches b ON b.id = d.branch_id
            ORDER BY d.code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<AttendanceDevice?> GetDeviceByApiKeyHashAsync(string apiKeyHash, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<AttendanceDevice>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name AS Name, branch_id AS BranchId,
                api_key_hash AS ApiKeyHash, is_active AS IsActive, created_at AS CreatedAt
            FROM attendance_devices
            WHERE api_key_hash = @apiKeyHash
            """, new { apiKeyHash }, cancellationToken: ct));
    }

    public async Task<Guid> CreateDeviceAsync(AttendanceDevice device, Guid? createdBy, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO attendance_devices (id, code, name, branch_id, api_key_hash, is_active, created_by)
            VALUES (@Id, @Code, @Name, @BranchId, @ApiKeyHash, @IsActive, @CreatedBy)
            RETURNING id
            """, new
            {
                device.Id,
                device.Code,
                device.Name,
                device.BranchId,
                device.ApiKeyHash,
                device.IsActive,
                CreatedBy = createdBy
            }, cancellationToken: ct));
    }

    public async Task<bool> SetDeviceActiveAsync(Guid deviceId, bool isActive, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE attendance_devices SET is_active = @isActive WHERE id = @deviceId
            """, new { deviceId, isActive }, cancellationToken: ct)) == 1;
    }

    public async Task<IReadOnlyList<AttendanceDeviceEmployeeCode>> ListMappingsAsync(Guid deviceId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AttendanceDeviceEmployeeCode>(new CommandDefinition("""
            SELECT m.id AS Id, m.device_id AS DeviceId,
                m.device_employee_code AS DeviceEmployeeCode, m.employee_id AS EmployeeId,
                e.code AS EmployeeCode, e.name_ar AS EmployeeName, m.created_at AS CreatedAt
            FROM attendance_device_employee_codes m
            JOIN employees e ON e.id = m.employee_id
            WHERE m.device_id = @deviceId
            ORDER BY m.device_employee_code
            """, new { deviceId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task UpsertMappingAsync(Guid deviceId, string deviceEmployeeCode, Guid employeeId, Guid? createdBy, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO attendance_device_employee_codes
                (id, device_id, device_employee_code, employee_id, created_by)
            VALUES (gen_random_uuid(), @deviceId, @deviceEmployeeCode, @employeeId, @createdBy)
            ON CONFLICT (device_id, device_employee_code) DO UPDATE SET
                employee_id = EXCLUDED.employee_id
            """, new { deviceId, deviceEmployeeCode, employeeId, createdBy }, cancellationToken: ct));
    }

    public async Task<Guid?> ResolveEmployeeAsync(Guid deviceId, string deviceEmployeeCode, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
            SELECT employee_id FROM attendance_device_employee_codes
            WHERE device_id = @deviceId AND device_employee_code = @deviceEmployeeCode
            """, new { deviceId, deviceEmployeeCode }, cancellationToken: ct));
    }

    public async Task<bool> HasAcceptedEventAsync(Guid deviceId, string deviceEmployeeCode,
        DateTimeOffset eventTimestamp, string direction, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1 FROM attendance_ingest_log
                WHERE device_id = @deviceId AND device_employee_code = @deviceEmployeeCode
                  AND event_timestamp = @eventTimestamp AND direction = @direction
                  AND status = 'accepted')
            """, new { deviceId, deviceEmployeeCode, eventTimestamp, direction }, cancellationToken: ct));
    }

    public async Task<bool> TryInsertAcceptedLogAsync(AttendanceIngestLogRow row, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var inserted = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            INSERT INTO attendance_ingest_log
                (id, device_id, device_employee_code, employee_id, event_timestamp, work_date,
                 direction, device_record_no, status, reason, payload)
            VALUES (@Id, @DeviceId, @DeviceEmployeeCode, @EmployeeId, @EventTimestamp, @WorkDate,
                 @Direction, @DeviceRecordNo, 'accepted', 'accepted', @Payload)
            ON CONFLICT (device_id, device_employee_code, event_timestamp, direction)
                WHERE status = 'accepted' DO NOTHING
            RETURNING id
            """, row, cancellationToken: ct));
        return inserted.HasValue;
    }

    public async Task InsertRejectedLogAsync(AttendanceIngestLogRow row, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO attendance_ingest_log
                (id, device_id, device_employee_code, employee_id, event_timestamp, work_date,
                 direction, device_record_no, status, reason, payload)
            VALUES (@Id, @DeviceId, @DeviceEmployeeCode, @EmployeeId, @EventTimestamp, @WorkDate,
                 @Direction, @DeviceRecordNo, 'rejected', @Reason, @Payload)
            """, row, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AcceptedAttendanceEvent>> ListAcceptedEventsAsync(Guid employeeId, DateOnly workDate, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AcceptedAttendanceEvent>(new CommandDefinition("""
            SELECT event_timestamp AS EventTimestamp, direction AS Direction
            FROM attendance_ingest_log
            WHERE employee_id = @employeeId AND work_date = @workDate AND status = 'accepted'
            ORDER BY event_timestamp
            """, new { employeeId, workDate }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<AttendanceIngestLogRow>> ListRecentIngestLogAsync(Guid deviceId, int limit = 50, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AttendanceIngestLogRow>(new CommandDefinition("""
            SELECT id AS Id, device_id AS DeviceId,
                device_employee_code AS DeviceEmployeeCode, employee_id AS EmployeeId,
                event_timestamp AS EventTimestamp, work_date AS WorkDate, direction AS Direction,
                device_record_no AS DeviceRecordNo, status AS Status, reason AS Reason,
                payload AS Payload, received_at AS ReceivedAt
            FROM attendance_ingest_log
            WHERE device_id = @deviceId
            ORDER BY received_at DESC
            LIMIT @limit
            """, new { deviceId, limit }, cancellationToken: ct));
        return rows.ToList();
    }

    // -- مزامنة السحب + ملفات تعريف الاستيراد (0255) --

    public async Task<AttendanceDevice?> GetDeviceAsync(Guid deviceId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<AttendanceDevice>(new CommandDefinition("""
            SELECT d.id AS Id, d.code AS Code, d.name AS Name, d.branch_id AS BranchId,
                b.name_ar AS BranchName, d.api_key_hash AS ApiKeyHash, d.is_active AS IsActive,
                d.created_at AS CreatedAt
            FROM attendance_devices d
            LEFT JOIN branches b ON b.id = d.branch_id
            WHERE d.id = @deviceId
            """, new { deviceId }, cancellationToken: ct));
    }

    public async Task<AttendanceDeviceSyncSettings?> GetSyncSettingsAsync(Guid deviceId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<AttendanceDeviceSyncSettings>(new CommandDefinition("""
            SELECT id AS Id, device_id AS DeviceId, sync_url AS SyncUrl,
                auth_kind AS AuthKind, auth_secret AS AuthSecret,
                auth_header_name AS AuthHeaderName, adapter_key AS AdapterKey,
                interval_minutes AS IntervalMinutes, is_enabled AS IsEnabled,
                last_sync_at AS LastSyncAt, last_sync_status AS LastSyncStatus,
                last_sync_message AS LastSyncMessage,
                last_sync_accepted AS LastSyncAccepted, last_sync_rejected AS LastSyncRejected,
                updated_at AS UpdatedAt
            FROM attendance_device_sync_settings
            WHERE device_id = @deviceId
            """, new { deviceId }, cancellationToken: ct));
    }

    public async Task UpsertSyncSettingsAsync(AttendanceDeviceSyncSettings settings, Guid? updatedBy, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO attendance_device_sync_settings
                (id, device_id, sync_url, auth_kind, auth_secret, auth_header_name,
                 adapter_key, interval_minutes, is_enabled, updated_by)
            VALUES (@Id, @DeviceId, @SyncUrl, @AuthKind, @AuthSecret, @AuthHeaderName,
                 @AdapterKey, @IntervalMinutes, @IsEnabled, @UpdatedBy)
            ON CONFLICT (device_id) DO UPDATE SET
                sync_url = EXCLUDED.sync_url, auth_kind = EXCLUDED.auth_kind,
                auth_secret = EXCLUDED.auth_secret, auth_header_name = EXCLUDED.auth_header_name,
                adapter_key = EXCLUDED.adapter_key, interval_minutes = EXCLUDED.interval_minutes,
                is_enabled = EXCLUDED.is_enabled, updated_by = EXCLUDED.updated_by,
                updated_at = now()
            """, new
            {
                settings.Id,
                settings.DeviceId,
                settings.SyncUrl,
                settings.AuthKind,
                settings.AuthSecret,
                settings.AuthHeaderName,
                settings.AdapterKey,
                settings.IntervalMinutes,
                settings.IsEnabled,
                UpdatedBy = updatedBy
            }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AttendanceDeviceSyncSettings>> ListEnabledSyncSettingsAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AttendanceDeviceSyncSettings>(new CommandDefinition("""
            SELECT s.id AS Id, s.device_id AS DeviceId, s.sync_url AS SyncUrl,
                s.auth_kind AS AuthKind, s.auth_secret AS AuthSecret,
                s.auth_header_name AS AuthHeaderName, s.adapter_key AS AdapterKey,
                s.interval_minutes AS IntervalMinutes, s.is_enabled AS IsEnabled,
                s.last_sync_at AS LastSyncAt, s.last_sync_status AS LastSyncStatus,
                s.last_sync_message AS LastSyncMessage,
                s.last_sync_accepted AS LastSyncAccepted, s.last_sync_rejected AS LastSyncRejected,
                s.updated_at AS UpdatedAt
            FROM attendance_device_sync_settings s
            JOIN attendance_devices d ON d.id = s.device_id
            WHERE s.is_enabled AND d.is_active
            ORDER BY s.device_id
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task UpdateSyncSettingsLastRunAsync(Guid deviceId, string status, string? message, int accepted, int rejected, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE attendance_device_sync_settings SET
                last_sync_at = now(), last_sync_status = @status,
                last_sync_message = @message, last_sync_accepted = @accepted,
                last_sync_rejected = @rejected, updated_at = now()
            WHERE device_id = @deviceId
            """, new { deviceId, status, message, accepted, rejected }, cancellationToken: ct));
    }

    public async Task<Guid> InsertSyncRunAsync(AttendanceSyncRun run, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO attendance_sync_runs
                (id, device_id, triggered_by, status, accepted, rejected, message)
            VALUES (@Id, @DeviceId, @TriggeredBy, @Status, @Accepted, @Rejected, @Message)
            RETURNING id
            """, run, cancellationToken: ct));
    }

    public async Task FinishSyncRunAsync(Guid runId, string status, string? message, int accepted, int rejected, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE attendance_sync_runs SET
                status = @status, message = @message,
                accepted = @accepted, rejected = @rejected, finished_at = now()
            WHERE id = @runId
            """, new { runId, status, message, accepted, rejected }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AttendanceSyncRun>> ListRecentSyncRunsAsync(Guid deviceId, int limit = 20, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AttendanceSyncRun>(new CommandDefinition("""
            SELECT id AS Id, device_id AS DeviceId, triggered_by AS TriggeredBy,
                status AS Status, accepted AS Accepted, rejected AS Rejected,
                message AS Message, started_at AS StartedAt, finished_at AS FinishedAt
            FROM attendance_sync_runs
            WHERE device_id = @deviceId
            ORDER BY started_at DESC
            LIMIT @limit
            """, new { deviceId, limit }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<AttendanceImportProfile>> ListImportProfilesAsync(Guid deviceId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync(new CommandDefinition("""
            SELECT id, device_id, name, mapping::text AS mapping, is_default, created_at, updated_at
            FROM attendance_import_profiles
            WHERE device_id = @deviceId
            ORDER BY is_default DESC, name
            """, new { deviceId }, cancellationToken: ct));
        return rows.Select(r => new AttendanceImportProfile
        {
            Id = r.id,
            DeviceId = r.device_id,
            Name = r.name,
            Mapping = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>((string)r.mapping)
                ?? new Dictionary<string, string>(),
            IsDefault = r.is_default,
            CreatedAt = r.created_at,
            UpdatedAt = r.updated_at
        }).ToList();
    }

    public async Task UpsertImportProfileAsync(AttendanceImportProfile profile, Guid? createdBy, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var mappingJson = System.Text.Json.JsonSerializer.Serialize(profile.Mapping);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO attendance_import_profiles
                (id, device_id, name, mapping, is_default, created_by)
            VALUES (@Id, @DeviceId, @Name, @Mapping::jsonb, @IsDefault, @CreatedBy)
            ON CONFLICT (device_id, name) DO UPDATE SET
                mapping = EXCLUDED.mapping, is_default = EXCLUDED.is_default,
                updated_at = now()
            """, new
            {
                profile.Id,
                profile.DeviceId,
                profile.Name,
                Mapping = mappingJson,
                profile.IsDefault,
                CreatedBy = createdBy
            }, cancellationToken: ct));
    }
}
