using Ubp.Core.Models;
using Ubp.Core.Paging;

namespace Ubp.Core.Contracts;

/// <summary>واجهة أجهزة البصمة — عقد في Core.</summary>
public interface IAttendanceDeviceRepository
{
    Task<IReadOnlyList<AttendanceDevice>> ListDevicesAsync(CancellationToken ct = default);
    Task<AttendanceDevice?> GetDeviceByApiKeyHashAsync(string apiKeyHash, CancellationToken ct = default);
    Task<Guid> CreateDeviceAsync(AttendanceDevice device, Guid? createdBy, CancellationToken ct = default);
    Task<bool> SetDeviceActiveAsync(Guid deviceId, bool isActive, CancellationToken ct = default);
    Task<IReadOnlyList<AttendanceDeviceEmployeeCode>> ListMappingsAsync(Guid deviceId, CancellationToken ct = default);
    /// <summary>روابط هذا الموظف في كل ماكينات البصمة — شاشة الموظف (0252).</summary>
    Task<IReadOnlyList<AttendanceDeviceEmployeeCode>> ListMappingsByEmployeeAsync(Guid employeeId, CancellationToken ct = default);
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

    // -- دفعات الاستيراد وإلغاء البصمات (0292) --
    Task<Guid> CreateImportBatchAsync(AttendanceImportBatch batch, Guid? createdBy, CancellationToken ct = default);
    Task FinishImportBatchAsync(Guid batchId, int accepted, int rejected, CancellationToken ct = default);
    Task<IReadOnlyList<AttendanceImportBatch>> ListRecentImportBatchesAsync(Guid? deviceId = null, int limit = 20, CancellationToken ct = default);
    Task<AttendanceImportBatch?> GetImportBatchAsync(Guid batchId, CancellationToken ct = default);
    Task<IReadOnlyList<(Guid EmployeeId, DateOnly WorkDate)>> ListBatchAffectedDaysAsync(Guid batchId, CancellationToken ct = default);
    Task<int> CancelImportBatchAsync(Guid batchId, Guid userId, string reason, CancellationToken ct = default);
    Task<IReadOnlyList<AttendanceIngestLogRow>> ListDayPunchesAsync(Guid employeeId, DateOnly workDate, CancellationToken ct = default);
    Task<AttendanceIngestLogRow?> CancelPunchAsync(Guid punchId, Guid userId, string reason, CancellationToken ct = default);
    Task<int> CancelDayPunchesAsync(Guid employeeId, DateOnly workDate, Guid userId, string reason, CancellationToken ct = default);
}
