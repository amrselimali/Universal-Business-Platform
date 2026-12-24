using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Ubp.Web.Endpoints;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// النواة العامة لربط ماكينات الحضور/البصمة (0252): استقبال موحد بمفتاح API،
/// منع تكرار، رفض المجهول/الموقوف، تحويل الأحداث إلى يوميات raw، واعتمادها
/// من شاشة الحضور — على ubp_test نظيفة (TestDb يعيد بناء المخطط ويشغّل كل
/// الميجريشنات بما فيها 0252).
/// </summary>
public sealed class AttendanceDeviceIngestTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public AttendanceDeviceIngestTests(TestDb db) => _db = db;

    private AttendanceIngestService IngestService() => new(
        new AttendanceDeviceRepository(_db.Factory),
        new PayrollOperationsRepository(_db.Factory));

    private AttendanceDeviceRepository DeviceRepo() => new(_db.Factory);
    private PayrollOperationsRepository OperationsRepo() => new(_db.Factory);

    private async Task<(AttendanceDevice Device, string RawKey, Guid EmployeeId)> SetupAsync(string tag)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("ATT-" + tag, "فرع اختبار البصمة " + tag);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "ATT-E-" + tag, NameAr = "موظف البصمة " + tag, BranchId = branch
        }, actor.UserId);
        var (device, rawKey) = await IngestService().CreateDeviceAsync(
            "ATT-DEV-" + tag, "ماكينة اختبار " + tag, branch, actor.UserId);
        await DeviceRepo().UpsertMappingAsync(device.Id, "M-" + tag, employeeId, actor.UserId);
        return (device, rawKey, employeeId);
    }

    private static CanonicalAttendanceEvent Ev(string code, DateTimeOffset time, string direction) => new()
    {
        DeviceEmployeeCode = code,
        EventTime = time,
        Direction = direction
    };

    private static readonly DateTimeOffset DayIn = new(2026, 12, 5, 8, 0, 0, TimeSpan.FromHours(2));
    private static readonly DateTimeOffset DayOut = new(2026, 12, 5, 16, 30, 0, TimeSpan.FromHours(2));

    [Fact]
    public async Task Valid_events_accepted_and_daily_row_is_raw_with_worked_hours()
    {
        var (device, _, employeeId) = await SetupAsync("S1");
        var response = await IngestService().IngestAsync(device,
            new[] { Ev("M-S1", DayIn, "in"), Ev("M-S1", DayOut, "out") });

        Assert.Equal(2, response.Results.Count);
        Assert.All(response.Results, r => Assert.True(r.Accepted));
        Assert.All(response.Results, r => Assert.Equal("accepted", r.Reason));

        var rows = await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId);
        var row = Assert.Single(rows);
        Assert.Equal(8.5m, row.WorkedHours);
        Assert.Equal(0m, row.OvertimeHours);
        Assert.Equal(0m, row.AbsenceHours);
        Assert.Equal("raw", row.Status);
    }

    [Fact]
    public async Task Duplicate_event_rejected_without_double_hours_or_second_daily_row()
    {
        var (device, _, employeeId) = await SetupAsync("S2");
        var service = IngestService();
        await service.IngestAsync(device, new[] { Ev("M-S2", DayIn, "in"), Ev("M-S2", DayOut, "out") });
        var replay = await service.IngestAsync(device, new[] { Ev("M-S2", DayIn, "in") });

        var item = Assert.Single(replay.Results);
        Assert.False(item.Accepted);
        Assert.Equal("duplicate", item.Reason);

        var rows = await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId);
        var row = Assert.Single(rows);
        Assert.Equal(8.5m, row.WorkedHours);
        var accepted = await DeviceRepo().ListAcceptedEventsAsync(employeeId, new DateOnly(2026, 12, 5));
        Assert.Equal(2, accepted.Count);
    }

    [Fact]
    public async Task Wrong_key_returns_null_and_disabled_device_is_inactive()
    {
        var (device, rawKey, _) = await SetupAsync("S3");
        var service = IngestService();

        Assert.Null(await service.AuthenticateAsync("مفتاح-خاطئ"));
        Assert.Null(await service.AuthenticateAsync(null));
        var found = await service.AuthenticateAsync(rawKey);
        Assert.NotNull(found);
        Assert.True(found!.IsActive);

        await DeviceRepo().SetDeviceActiveAsync(device.Id, false);
        var disabled = await service.AuthenticateAsync(rawKey);
        Assert.NotNull(disabled);
        Assert.False(disabled!.IsActive);
    }

    [Fact]
    public async Task Unknown_employee_code_rejected_and_logged()
    {
        var (device, _, employeeId) = await SetupAsync("S4");
        var response = await IngestService().IngestAsync(device,
            new[] { Ev("M-UNKNOWN", DayIn, "in") });

        var item = Assert.Single(response.Results);
        Assert.False(item.Accepted);
        Assert.Equal("unknown_employee_code", item.Reason);

        var rows = await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId);
        Assert.Empty(rows);
        var log = await DeviceRepo().ListRecentIngestLogAsync(device.Id);
        var rejected = Assert.Single(log, l => l.DeviceEmployeeCode == "M-UNKNOWN");
        Assert.Equal("rejected", rejected.Status);
        Assert.Equal("unknown_employee_code", rejected.Reason);
    }

    [Fact]
    public async Task Future_timestamp_and_invalid_direction_rejected()
    {
        var (device, _, _) = await SetupAsync("S5");
        var future = DateTimeOffset.UtcNow.AddDays(30);
        var response = await IngestService().IngestAsync(device,
            new[]
            {
                Ev("M-S5", future, "in"),
                Ev("M-S5", DayIn, "sideways")
            });

        Assert.Equal(2, response.Results.Count);
        Assert.Equal("future_timestamp", response.Results[0].Reason);
        Assert.Equal("invalid_direction", response.Results[1].Reason);
        Assert.All(response.Results, r => Assert.False(r.Accepted));
    }

    [Fact]
    public async Task Imported_row_can_be_approved_from_attendance_screen_path()
    {
        var (device, _, employeeId) = await SetupAsync("S6");
        var actor = await _db.AdminActorAsync();
        await IngestService().IngestAsync(device,
            new[] { Ev("M-S6", DayIn, "in"), Ev("M-S6", DayOut, "out") });

        var approved = await OperationsRepo().ApproveAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), new[] { employeeId }, actor.UserId);
        Assert.Equal(1, approved);

        var row = Assert.Single(await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId));
        Assert.Equal("approved", row.Status);
        Assert.Equal(8.5m, row.WorkedHours);
    }

    [Fact]
    public async Task Payroll_engine_read_path_sees_imported_row_like_manual_row()
    {
        // محرك المرتبات يقرأ اليوميات عبر ListAttendanceAsync نفسها — فيجب أن يرى
        // المستورَد كما يرى اليدوي تماماً.
        var (device, _, employeeId) = await SetupAsync("S7");
        var actor = await _db.AdminActorAsync();
        await IngestService().IngestAsync(device,
            new[] { Ev("M-S7", DayIn, "in"), Ev("M-S7", DayOut, "out") });
        await OperationsRepo().UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId,
            WorkDate = new DateOnly(2026, 12, 6), WorkedHours = 7.5m,
            OvertimeHours = 0, AbsenceHours = 0, Status = "raw"
        });

        var rows = await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 6), employeeId);
        Assert.Equal(2, rows.Count);
        Assert.Equal(8.5m, rows[0].WorkedHours);
        Assert.Equal("raw", rows[0].Status);
        Assert.Equal(7.5m, rows[1].WorkedHours);
        Assert.Equal(rows[0].GetType(), rows[1].GetType());
    }

    [Fact]
    public async Task Manual_entry_and_approval_not_broken_and_approved_row_not_overwritten()
    {
        var (device, _, employeeId) = await SetupAsync("S8");
        var actor = await _db.AdminActorAsync();
        var date = new DateOnly(2026, 12, 5);
        await OperationsRepo().UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, WorkDate = date,
            WorkedHours = 7.5m, OvertimeHours = 1m, AbsenceHours = 0, Status = "raw"
        });
        Assert.Equal(1, await OperationsRepo().ApproveAttendanceAsync(date, date, new[] { employeeId }, actor.UserId));

        // حدث مستورَد بعد الاعتماد يُرفَض صراحة (0292) واليومية المعتمَدة لا تُمس.
        var response = await IngestService().IngestAsync(device,
            new[] { Ev("M-S8", DayIn, "in"), Ev("M-S8", DayOut, "out") });
        Assert.All(response.Results, r => Assert.False(r.Accepted));
        Assert.All(response.Results, r => Assert.Equal("attendance_day_locked", r.Reason));

        var row = Assert.Single(await OperationsRepo().ListAttendanceAsync(date, date, employeeId));
        Assert.Equal("approved", row.Status);
        Assert.Equal(7.5m, row.WorkedHours);
        Assert.Equal(1m, row.OvertimeHours);
    }

    [Fact]
    public async Task Webhook_endpoint_accepts_batch_and_rejects_bad_key_with_401()
    {
        var (device, rawKey, employeeId) = await SetupAsync("S9");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAttendanceDeviceRepository>(new AttendanceDeviceRepository(_db.Factory));
        services.AddSingleton<IPayrollOperationsRepository>(new PayrollOperationsRepository(_db.Factory));
        services.AddSingleton<AttendanceIngestService>();
        services.AddSingleton<GenericHttpJsonAttendanceAdapter>();
        var provider = services.BuildServiceProvider();

        async Task<(int Status, string Body)> CallAsync(string? key, string json)
        {
            var context = new DefaultHttpContext { RequestServices = provider };
            if (key is not null) context.Request.Headers["X-Device-Api-Key"] = key;
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
            context.Response.Body = new MemoryStream();
            var result = await AttendanceWebhookEndpoints.ReceiveAsync(context,
                provider.GetRequiredService<AttendanceIngestService>(),
                provider.GetRequiredService<GenericHttpJsonAttendanceAdapter>(),
                CancellationToken.None);
            await result.ExecuteAsync(context);
            context.Response.Body.Seek(0, SeekOrigin.Begin);
            var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
            return (context.Response.StatusCode, body);
        }

        var (status, body) = await CallAsync(rawKey,
            """[{"device_employee_code":"M-S9","event_time":"2026-12-05T08:00:00+02:00","direction":"in"},""" +
            """{"device_employee_code":"M-S9","event_time":"2026-12-05T16:30:00+02:00","direction":"out"}]""");
        Assert.Equal(200, status);
        Assert.Contains("\"accepted\":true", body);

        var rows = await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId);
        Assert.Single(rows);

        var (badStatus, _) = await CallAsync("مفتاح-خاطئ",
            """{"device_employee_code":"M-S9","event_time":"2026-12-05T08:00:00+02:00","direction":"in"}""");
        Assert.Equal(401, badStatus);

        await DeviceRepo().SetDeviceActiveAsync(device.Id, false);
        var (disabledStatus, _) = await CallAsync(rawKey,
            """{"device_employee_code":"M-S9","event_time":"2026-12-05T08:00:00+02:00","direction":"in"}""");
        Assert.Equal(401, disabledStatus);
    }
}
