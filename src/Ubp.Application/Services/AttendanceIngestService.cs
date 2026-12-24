using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// استقبال أحداث الحضور من الأجهزة — النواة العامة المحايدة للبائع (0252).
/// قواعد التحويل إلى يوميات (موثقة):
/// - work_date = تاريخ event_time في إزاحته المرسَلة.
/// - ساعات العمل = آخر خروج − أول دخول في اليوم (تُقرَّب لمنزلتين، ولا تقل عن 0)؛
///   بلا خروج (أو بلا دخول) تبقى 0 حتى يصل الطرف الآخر.
/// - دمج لا كتابة كاملة: البصمة تحدّث ساعات العمل ووقتي الدخول/الخروج
///   المحليين (0286 — لتظهر البصمة الناقصة بطرف واحد) وتحفظ إضافي/غياب/عطلة
///   الوردية وحالة الصف القائم، والوقتان اليدويان لا يُمَسّان.
/// - صف جديد حالته raw (مثل اليدوي) ويُعتمَد من شاشة الحضور القائمة.
/// - صف يومية معتمَد (approved) لا يعيد الاستقبال كتابته أبداً — الحدث يُقبَل
///   ويُسجَّل، لكن اليومية المعتمَدة تبقى كما اعتُمدت. الاستثناء الوحيد:
///   تفريغ يوميات دفعة ملغاة (clearingBatchJournal) يعيد حساب المعتمد من
///   البصمات المتبقية فقط ويعيده خاماً إن تغيّر.
/// - الطوابع الزمنية بعد أكثر من 24 ساعة من الآن تُرفَض (future_timestamp).
/// </summary>
public sealed class AttendanceIngestService
{
    /// <summary>سماحية انحراف ساعة الجهاز عن السيرفر قبل اعتبار الطابع مستقبلياً.</summary>
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromHours(24);

    private const int MaxPayloadChars = 4000;

    private readonly IAttendanceDeviceRepository _devices;
    private readonly IPayrollOperationsRepository _operations;

    public AttendanceIngestService(IAttendanceDeviceRepository devices,
        IPayrollOperationsRepository operations)
    {
        _devices = devices;
        _operations = operations;
    }

    // -- مفاتيح API: نفس نمط توكنات AuthService (48 بايت عشوائية Base64URL +
    //    SHA-256 hex يُخزَّن؛ الخام لا يُخزَّن أبداً ولا يُسترجَع بعد الإنشاء). --

    public static string NewRawApiKey() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(48))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static string HashApiKey(string apiKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey))).ToLowerInvariant();

    /// <summary>ينشئ جهازاً ويرجع (الجهاز، المفتاح الخام) — الخام يُعرَض مرة واحدة فقط.</summary>
    public async Task<(AttendanceDevice Device, string RawApiKey)> CreateDeviceAsync(
        string code, string name, Guid? branchId, Guid? createdBy, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("Device code is required.", nameof(code));
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Device name is required.", nameof(name));
        var rawKey = NewRawApiKey();
        var device = new AttendanceDevice
        {
            Id = Guid.NewGuid(),
            Code = code.Trim(),
            Name = name.Trim(),
            BranchId = branchId,
            ApiKeyHash = HashApiKey(rawKey),
            IsActive = true
        };
        await _devices.CreateDeviceAsync(device, createdBy, ct);
        return (device, rawKey);
    }

    /// <summary>مصادقة المفتاح الخام: ترجع الجهاز أو null (مجهول/خاطئ)؛ والإيقاف يُفحَص عبر IsActive.</summary>
    public Task<AttendanceDevice?> AuthenticateAsync(string? rawApiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawApiKey)) return Task.FromResult<AttendanceDevice?>(null);
        return _devices.GetDeviceByApiKeyHashAsync(HashApiKey(rawApiKey.Trim()), ct);
    }

    /// <summary>يستقبل دفعة أحداث لجهاز مصادَق عليه ومفعّل؛ نتيجة مستقلة لكل حدث.</summary>
    public async Task<AttendanceIngestResponse> IngestAsync(AttendanceDevice device,
        IReadOnlyList<CanonicalAttendanceEvent> events, CancellationToken ct = default,
        Guid? importBatchId = null)
    {
        var response = new AttendanceIngestResponse();
        foreach (var ev in events)
        {
            response.Results.Add(await IngestOneAsync(device, ev, importBatchId, ct));
        }
        return response;
    }

    private async Task<AttendanceIngestResultItem> IngestOneAsync(AttendanceDevice device,
        CanonicalAttendanceEvent ev, Guid? importBatchId, CancellationToken ct)
    {
        var result = new AttendanceIngestResultItem
        {
            DeviceEmployeeCode = ev.DeviceEmployeeCode,
            EventTime = ev.EventTime?.ToString("o"),
            Direction = ev.Direction
        };
        var payload = Truncate(JsonSerializer.Serialize(ev));

        async Task<AttendanceIngestResultItem> RejectAsync(string reason, Guid? employeeId,
            DateTimeOffset? timestamp, DateOnly? workDate)
        {
            result.Accepted = false;
            result.Reason = reason;
            if (timestamp is not null && workDate is not null)
            {
                await _devices.InsertRejectedLogAsync(new AttendanceIngestLogRow
                {
                    Id = Guid.NewGuid(),
                    DeviceId = device.Id,
                    DeviceEmployeeCode = ev.DeviceEmployeeCode,
                    EmployeeId = employeeId,
                    EventTimestamp = timestamp.Value.ToUniversalTime(),
                    EventLocalTime = TimeOnly.FromDateTime(timestamp.Value.DateTime),
                    WorkDate = workDate.Value,
                    Direction = ev.Direction,
                    DeviceRecordNo = ev.DeviceRecordNo,
                    Reason = reason,
                    Payload = payload,
                    ImportBatchId = importBatchId
                }, ct);
            }
            return result;
        }

        if (string.IsNullOrWhiteSpace(ev.DeviceEmployeeCode))
        {
            result.Accepted = false;
            result.Reason = AttendanceIngestReasons.MissingField;
            return result;
        }
        if (ev.EventTime is null)
            return await RejectAsync(AttendanceIngestReasons.InvalidTimestamp, null, null, null);
        if (ev.Direction is not ("in" or "out"))
        {
            return await RejectAsync(AttendanceIngestReasons.InvalidDirection, null,
                ev.EventTime.Value, WorkDateOf(ev.EventTime.Value));
        }

        // تاريخ العمل من الإزاحة المرسَلة؛ أما التخزين/المقارنة فيكونان UTC لأن
        // Npgsql يرفض DateTimeOffset بإزاحة غير صفرية في timestamptz.
        var timestamp = ev.EventTime.Value.ToUniversalTime();
        var workDate = WorkDateOf(ev.EventTime.Value);
        if (timestamp > DateTimeOffset.UtcNow + FutureTolerance)
            return await RejectAsync(AttendanceIngestReasons.FutureTimestamp, null, timestamp, workDate);

        if (await _devices.HasAcceptedEventAsync(device.Id, ev.DeviceEmployeeCode, timestamp, ev.Direction, ct))
            return await RejectAsync(AttendanceIngestReasons.Duplicate, null, timestamp, workDate);

        var employeeId = await _devices.ResolveEmployeeAsync(device.Id, ev.DeviceEmployeeCode, ct);
        if (employeeId is null)
            return await RejectAsync(AttendanceIngestReasons.UnknownEmployeeCode, null, timestamp, workDate);

        // يوم معتمد أو داخل دورة مرتبات معتمدة: ارفض الحدث صراحة بدل قبوله
        // بصمت دون تغيير اليومية، فيظهر في نتيجة الاستيراد (0292).
        var existingDay = (await _operations.ListAttendanceAsync(workDate, workDate, employeeId, ct))
            .SingleOrDefault();
        if (existingDay?.Status == "approved"
            || await _operations.IsAttendanceLockedByPayrollAsync(employeeId.Value, workDate, ct))
            return await RejectAsync(AttendanceIngestReasons.AttendanceDayLocked,
                employeeId, timestamp, workDate);

        var inserted = await _devices.TryInsertAcceptedLogAsync(new AttendanceIngestLogRow
        {
            Id = Guid.NewGuid(),
            DeviceId = device.Id,
            DeviceEmployeeCode = ev.DeviceEmployeeCode,
            EmployeeId = employeeId,
            EventTimestamp = timestamp,
            EventLocalTime = TimeOnly.FromDateTime(ev.EventTime!.Value.DateTime),
            WorkDate = workDate,
            Direction = ev.Direction,
            DeviceRecordNo = ev.DeviceRecordNo,
            Reason = AttendanceIngestReasons.Accepted,
            Payload = payload,
            ImportBatchId = importBatchId
        }, ct);
        if (!inserted)
            return await RejectAsync(AttendanceIngestReasons.Duplicate, employeeId, timestamp, workDate);

        var reopened = await RecomputeDailyAsync(employeeId.Value, workDate, ct);
        result.Accepted = true;
        result.Reason = reopened
            ? AttendanceIngestReasons.AcceptedDayReopened
            : AttendanceIngestReasons.Accepted;
        return result;
    }

    /// <summary>تاريخ العمل = تاريخ الطابع الزمني في إزاحته المرسَلة.</summary>
    public static DateOnly WorkDateOf(DateTimeOffset timestamp) =>
        DateOnly.FromDateTime(timestamp.DateTime);

    /// <summary>
    /// يعيد حساب يومية الموظف لذلك التاريخ من الأحداث المقبولة كلها.
    /// clearingBatchJournal (إلغاء دفعة استيراد فقط): يفرّغ اليومية حتى لو
    /// معتمدة، فتُحسب من البصمات المتبقية فقط بلا وقتيها اليدويين/المعتمدين.
    /// </summary>
    /// <returns>true إن أُعيد يوم معالَج/معتمَد إلى خام لتغيّر ساعاته.</returns>
    public async Task<bool> RecomputeDailyAsync(Guid employeeId, DateOnly workDate,
        CancellationToken ct = default, bool clearingBatchJournal = false)
    {
        var existing = (await _operations.ListAttendanceAsync(workDate, workDate, employeeId, ct))
            .SingleOrDefault();
        // يومية معتمَدة لا تُكتَب فوقها أبداً إلا عند تفريغ دفعة ملغاة.
        if (existing is not null && existing.Status == "approved"
            && !clearingBatchJournal) return false;

        var events = await _devices.ListAcceptedEventsAsync(employeeId, workDate, ct);
        var instants = events.Select(e => (
            Instant: new DateTimeOffset(DateTime.SpecifyKind(e.EventTimestamp, DateTimeKind.Utc)),
            e.Direction, e.EventLocalTime)).ToList();
        var firstInEvent = instants.Where(e => e.Direction == "in")
            .OrderBy(e => e.Instant).FirstOrDefault();
        var lastOutEvent = instants.Where(e => e.Direction == "out")
            .OrderByDescending(e => e.Instant).FirstOrDefault();
        var firstIn = firstInEvent.Instant;
        var lastOut = lastOutEvent.Instant;
        decimal worked = 0;
        if (firstIn != default && lastOut != default && lastOut > firstIn)
            worked = Math.Round((decimal)(lastOut - firstIn).TotalHours, 2);
        // وقتا اليومية من البصمات المحلية (0286) حتى تظهر البصمة الناقصة بطرف
        // واحد في قائمة الحالات قبل الحساب — والوقتان اليدويان (يومية معالجة
        // بوقتين) لا يُمَسّان. أما الطرف الذي لا بصمة مقبولة له فيُفرَّغ وقته
        // ولا يُحتفظ بوقت قديم من دفعة ملغاة، وإلا ظهر اليوم بوقتين كاملين
        // وساعات صفر واختفى من حالات البصمة الناقصة.
        var manualTimes = !clearingBatchJournal
            && existing is { Status: "processed", CheckIn: not null, CheckOut: not null };
        var checkIn = manualTimes ? existing!.CheckIn
            : firstIn == default ? null : firstInEvent.EventLocalTime ?? existing?.CheckIn;
        var checkOut = manualTimes ? existing!.CheckOut
            : lastOut == default ? null : lastOutEvent.EventLocalTime ?? existing?.CheckOut;
        // يوم معالَج (أو معتمَد عند تفريغ دفعة) تغيّرت ساعاته بالبصمة يعود
        // خاماً حتى يُراجَع ويُعاد تطبيق الوردية/الاعتماد — لا تتغير الساعات
        // وتبقى الحالة كما هي.
        var reopened = (existing?.Status == "processed"
                || (clearingBatchJournal && existing?.Status == "approved"))
            && (existing!.WorkedHours != worked || existing.CheckIn != checkIn
                || existing.CheckOut != checkOut);

        // المرحلة 1 — دمج لا كتابة كاملة: البصمة تملك ساعات العمل فقط؛
        // إضافي/غياب/عطلة الوردية ووقتا الدخول/الخروج اليدويان وحالة الصف
        // تُحفظ كما هي فلا يمسح حدث بصمة تطبيقَ وردية سابقاً.
        await _operations.UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            EmployeeId = employeeId,
            WorkDate = workDate,
            WorkedHours = worked,
            OvertimeHours = existing?.OvertimeHours ?? 0,
            AbsenceHours = existing?.AbsenceHours ?? 0, LateHours = existing?.LateHours ?? 0,
            WeekendOvertimeHours = existing?.WeekendOvertimeHours ?? 0,
            WeekendOvertimeMultiplier = existing?.WeekendOvertimeMultiplier ?? 1m,
            CheckIn = checkIn,
            CheckOut = checkOut,
            Status = reopened ? "raw" : existing?.Status ?? "raw"
        }, ct, overrideApproved: clearingBatchJournal);
        return reopened;
    }

    private static string Truncate(string value) =>
        value.Length <= MaxPayloadChars ? value : value[..MaxPayloadChars];
}
