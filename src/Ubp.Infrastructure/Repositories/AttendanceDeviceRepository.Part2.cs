using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من AttendanceDeviceRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class AttendanceDeviceRepository
{
    /// <summary>روابط الموظف في كل الماكينات (شاشة الموظف) — مع كود الماكينة واسمها للعرض.</summary>
    public async Task<IReadOnlyList<AttendanceDeviceEmployeeCode>> ListMappingsByEmployeeAsync(
        Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AttendanceDeviceEmployeeCode>(new CommandDefinition("""
            SELECT m.id AS Id, m.device_id AS DeviceId,
                m.device_employee_code AS DeviceEmployeeCode, m.employee_id AS EmployeeId,
                CASE WHEN e.is_senior_management AND NOT @canViewSenior
                     THEN NULL ELSE e.code END AS EmployeeCode,
                CASE WHEN e.is_senior_management AND NOT @canViewSenior
                     THEN 'موظف إدارة عليا' ELSE e.name_ar END AS EmployeeName,
                d.code AS DeviceCode, d.name AS DeviceName, m.created_at AS CreatedAt
            FROM attendance_device_employee_codes m
            JOIN employees e ON e.id = m.employee_id
            JOIN attendance_devices d ON d.id = m.device_id
            WHERE m.employee_id = @employeeId
              AND (@canViewSenior OR NOT e.is_senior_management)
            ORDER BY d.code
            """, new { employeeId, canViewSenior = _senior.CanViewSeniorManagement },
            cancellationToken: ct));
        return rows.ToList();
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
