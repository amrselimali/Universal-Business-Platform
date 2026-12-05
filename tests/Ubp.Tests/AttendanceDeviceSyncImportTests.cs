using System.Net;
using System.Text;
using ClosedXML.Excel;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// مزامنة سحب الحضور عبر الإنترنت (0255) + استيراد Excel/CSV (0255):
/// سحب من رابط وهمي، فشل الاعتماد بلا صفوف، منع ازدواج إعادة
/// المزامنة، رفض روابط LAN عند الحفظ، استيراد Excel/CSV بالمعاينة والربط،
/// ربط خاطئ بلا كتابة، وقالب قابل للتنزيل — على ubp_test نظيفة.
/// ملاحظة بيئية: بوابة شبكة هذا الجهاز تمنع أي HttpClient في dotnet من الوصول
/// لـ loopback (جرّبنا HttpListener حقيقي + UseProxy=false — نفس الرفض، بينما
/// curl يصل)، لذا الرابط الوهمي هنا معالج HttpMessageHandler يرد بنفس
/// JSON/401 الذي كان سيرده خادم محلي؛ مسار الخدمة مطابق.
/// وallowPrivateHosts: true في خدمة الاختبار فقط؛ مسار الإنتاج يرفض المضيف الخاص.
/// </summary>
public sealed class AttendanceDeviceSyncImportTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public AttendanceDeviceSyncImportTests(TestDb db) => _db = db;

    /// <summary>خادم HTTP وهمي على مستوى HttpMessageHandler (بلا سوكت حقيقي) — انظر التعليق أعلاه.</summary>
    private sealed class FakeAttendanceHttpHandler : HttpMessageHandler
    {
        private readonly string _json;
        private readonly string? _requiredBearer;
        public FakeAttendanceHttpHandler(string json, string? requiredBearer)
        { _json = json; _requiredBearer = requiredBearer; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (_requiredBearer is not null
                && request.Headers.Authorization?.Parameter != _requiredBearer)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                { Content = new StringContent("{\"error\":\"unauthorized\"}", Encoding.UTF8, "application/json") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(_json, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class TestHttpClientFactory : IHttpClientFactory
    {
        private readonly string? _json;
        private readonly string? _requiredBearer;
        public TestHttpClientFactory(string? json = null, string? requiredBearer = null)
        { _json = json; _requiredBearer = requiredBearer; }
        public HttpClient CreateClient(string name) =>
            new(new FakeAttendanceHttpHandler(_json ?? "[]", _requiredBearer));
    }

    private AttendanceIngestService IngestService() => new(
        new AttendanceDeviceRepository(_db.Factory),
        new PayrollOperationsRepository(_db.Factory));

    private AttendanceDeviceRepository DeviceRepo() => new(_db.Factory);
    private PayrollOperationsRepository OperationsRepo() => new(_db.Factory);

    private AttendanceSyncService SyncService(bool allowPrivateHosts,
        string? json = null, string? requiredBearer = null) => new(
        DeviceRepo(), IngestService(), new TestHttpClientFactory(json, requiredBearer),
        new IAttendanceDeviceAdapter[] { new GenericHttpJsonAttendanceAdapter() },
        allowPrivateHosts);

    private AttendanceFileImportService ImportService() => new(IngestService());

    private static readonly DateTimeOffset DayIn = new(2026, 12, 5, 8, 0, 0, TimeSpan.FromHours(2));
    private static readonly DateTimeOffset DayOut = new(2026, 12, 5, 16, 30, 0, TimeSpan.FromHours(2));

    private async Task<(AttendanceDevice Device, string RawKey, Guid EmployeeId)> SetupAsync(string tag)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("SYN-" + tag, "فرع اختبار المزامنة " + tag);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "SYN-E-" + tag, NameAr = "موظف المزامنة " + tag, BranchId = branch
        }, actor.UserId);
        var (device, rawKey) = await IngestService().CreateDeviceAsync(
            "SYN-DEV-" + tag, "ماكينة مزامنة " + tag, branch, actor.UserId);
        await DeviceRepo().UpsertMappingAsync(device.Id, "M-" + tag, employeeId, actor.UserId);
        return (device, rawKey, employeeId);
    }

    private static string EventsJson(string tag) =>
        "[{\"device_employee_code\":\"M-" + tag + "\",\"event_time\":\"2026-12-05T08:00:00+02:00\",\"direction\":\"in\"}," +
        "{\"device_employee_code\":\"M-" + tag + "\",\"event_time\":\"2026-12-05T16:30:00+02:00\",\"direction\":\"out\"}]";

    private static AttendanceDeviceSyncSettings Settings(Guid deviceId, string url,
        string authKind = "none", string? secret = null, int interval = 60, bool enabled = true) => new()
    {
        Id = Guid.NewGuid(),
        DeviceId = deviceId,
        SyncUrl = url,
        AuthKind = authKind,
        AuthSecret = secret,
        AdapterKey = "generic-http-json",
        IntervalMinutes = interval,
        IsEnabled = enabled
    };

    private async Task<AttendanceFileImportPreview> PreviewXlsxAsync(string tag, string[] headers,
        string[][] rows, Dictionary<string, string> mapping)
    {
        await using var output = new MemoryStream();
        await using (var writer = new XlsxStreamWriter(output, new[] { "attendance" }))
        {
            await writer.StartSheetAsync(0);
            await writer.WriteHeaderAsync(headers);
            foreach (var row in rows)
                await writer.WriteRowAsync(row.Select(XlsxCell.FromText).ToArray());
            await writer.EndSheetAsync();
        }
        await using var input = new MemoryStream(output.ToArray());
        return await ImportService().PreviewAsync(input, $"import-{tag}.xlsx", mapping);
    }

    [Fact]
    public async Task Sync_from_local_http_server_ingests_raw_daily_rows()
    {
        var (device, _, employeeId) = await SetupAsync("Y1");
        var sync = SyncService(allowPrivateHosts: true, EventsJson("Y1"));
        await sync.SaveSettingsAsync(Settings(device.Id, "https://fake-vendor.example/attendance/"), null);

        var result = await sync.SyncDeviceAsync(device.Id, "manual");

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, result.Accepted);
        Assert.Equal(0, result.Rejected);
        var rows = await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId);
        var row = Assert.Single(rows);
        Assert.Equal(8.5m, row.WorkedHours);
        Assert.Equal("raw", row.Status);
        var runs = await DeviceRepo().ListRecentSyncRunsAsync(device.Id);
        var run = Assert.Single(runs);
        Assert.Equal("ok", run.Status);
        Assert.Equal("manual", run.TriggeredBy);
    }

    [Fact]
    public async Task Sync_with_wrong_auth_records_failure_without_rows()
    {
        var (device, _, employeeId) = await SetupAsync("Y2");
        var sync = SyncService(allowPrivateHosts: true, EventsJson("Y2"), "correct-token");
        await sync.SaveSettingsAsync(Settings(device.Id, "https://fake-vendor.example/attendance/",
            authKind: "bearer", secret: "wrong-token"), null);

        var result = await sync.SyncDeviceAsync(device.Id, "manual");

        Assert.False(result.Success);
        Assert.Contains("401", result.Message);
        Assert.Empty(await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId));
        var runs = await DeviceRepo().ListRecentSyncRunsAsync(device.Id);
        Assert.Equal("failed", Assert.Single(runs).Status);
    }

    [Fact]
    public async Task Sync_replay_is_idempotent_and_due_check_respects_interval()
    {
        var (device, _, employeeId) = await SetupAsync("Y3");
        var sync = SyncService(allowPrivateHosts: true, EventsJson("Y3"));
        await sync.SaveSettingsAsync(Settings(device.Id, "https://fake-vendor.example/attendance/"), null);

        var first = await sync.SyncDeviceAsync(device.Id, "manual");
        var second = await sync.SyncDeviceAsync(device.Id, "manual");

        Assert.True(first.Success);
        Assert.Equal(2, first.Accepted);
        Assert.True(second.Success);
        Assert.Equal(0, second.Accepted);
        Assert.Equal(2, second.Rejected); // مكررات عبر نفس منع التكرار
        var rows = await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId);
        Assert.Single(rows);
        Assert.Equal(8.5m, rows[0].WorkedHours);

        // حان موعدها؟ لا — آخر مزامنة الآن والفترة 60 دقيقة.
        Assert.Empty(await sync.SyncDueDevicesAsync());
    }

    [Fact]
    public async Task Lan_urls_rejected_on_save_but_public_literal_ip_accepted()
    {
        var (device, _, _) = await SetupAsync("Y4");
        var sync = SyncService(allowPrivateHosts: false); // مسار الإنتاج الافتراضي

        foreach (var badUrl in new[]
        {
            "http://192.168.1.10/attendance/",
            "http://10.0.0.5/attendance/",
            "http://172.16.0.9/attendance/",
            "http://127.0.0.1:8080/attendance/",
            "http://localhost:8080/attendance/"
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                sync.SaveSettingsAsync(Settings(device.Id, badUrl), null));
        }

        // عنوان حرفي عام يُقبَل عند الحفظ (بلا DNS).
        await sync.SaveSettingsAsync(Settings(device.Id, "http://8.8.8.8/attendance/"), null);
        var saved = await DeviceRepo().GetSyncSettingsAsync(device.Id);
        Assert.NotNull(saved);
        Assert.Equal("http://8.8.8.8/attendance/", saved!.SyncUrl);
        Assert.Equal("generic-http-json", saved.AdapterKey);
    }

    [Fact]
    public async Task Sync_disabled_or_stopped_device_does_not_fetch()
    {
        var (device, _, _) = await SetupAsync("Y5");
        var sync = SyncService(allowPrivateHosts: true);
        await sync.SaveSettingsAsync(Settings(device.Id, "http://127.0.0.1:9/attendance/",
            enabled: false), null);

        var disabled = await sync.SyncDeviceAsync(device.Id, "manual");
        Assert.False(disabled.Success);
        Assert.Contains("غير مفعّلة", disabled.Message);

        await DeviceRepo().SetDeviceActiveAsync(device.Id, false);
        await sync.SaveSettingsAsync(Settings(device.Id, "http://127.0.0.1:9/attendance/",
            enabled: true), null);
        var stopped = await sync.SyncDeviceAsync(device.Id, "manual");
        Assert.False(stopped.Success);
        Assert.Contains("موقوف", stopped.Message);
    }

    [Fact]
    public async Task Excel_import_preview_and_execute_ingests_raw_rows()
    {
        var (device, _, employeeId) = await SetupAsync("Y6");
        var mapping = new Dictionary<string, string>
        {
            ["device_employee_code"] = "device_employee_code",
            ["event_time"] = "event_time",
            ["direction"] = "direction",
            ["device_record_no"] = "device_record_no"
        };
        var preview = await PreviewXlsxAsync("Y6",
            new[] { "device_employee_code", "event_time", "direction", "device_record_no" },
            new[]
            {
                new[] { "M-Y6", "2026-12-05 08:00", "in", "11" },
                new[] { "M-Y6", "2026-12-05 16:30", "out", "12" }
            }, mapping);

        Assert.False(preview.HasErrors);
        Assert.Equal(2, preview.ValidEvents.Count);
        Assert.Equal(2, preview.PreviewRows.Count);

        var response = await ImportService().ExecuteAsync(device, preview);
        Assert.Equal(2, response.Results.Count(r => r.Accepted));

        var rows = await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId);
        var row = Assert.Single(rows);
        Assert.Equal(8.5m, row.WorkedHours);
        Assert.Equal("raw", row.Status);

        // إعادة تنفيذ نفس المعاينة: مكررات تُرفَض، بلا ازدواج.
        var replay = await ImportService().ExecuteAsync(device, preview);
        Assert.All(replay.Results, r => Assert.False(r.Accepted));
        Assert.Single(await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId));
    }

    [Fact]
    public async Task Csv_import_uses_same_mapping_path_and_arabic_directions()
    {
        var (device, _, employeeId) = await SetupAsync("Y7");
        var mapping = new Dictionary<string, string>
        {
            ["device_employee_code"] = "كود الموظف",
            ["event_time"] = "الوقت",
            ["direction"] = "الاتجاه"
        };
        var csv = "كود الموظف,الوقت,الاتجاه\nM-Y7,2026-12-05 08:00,دخول\nM-Y7,2026-12-05 16:30,خروج\n";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var preview = await ImportService().PreviewAsync(stream, "import-Y7.csv", mapping);

        Assert.False(preview.HasErrors);
        Assert.Equal(2, preview.ValidEvents.Count);
        Assert.Equal("in", preview.ValidEvents[0].Direction);
        Assert.Equal("out", preview.ValidEvents[1].Direction);

        await ImportService().ExecuteAsync(device, preview);
        var row = Assert.Single(await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId));
        Assert.Equal(8.5m, row.WorkedHours);
    }

    [Fact]
    public async Task Bad_mapping_shows_numbered_errors_and_writes_nothing()
    {
        var (device, _, employeeId) = await SetupAsync("Y8");
        var mapping = new Dictionary<string, string>
        {
            ["device_employee_code"] = "device_employee_code",
            ["event_time"] = "event_time"
            // direction بلا ربط — حقل مطلوب
        };
        var preview = await PreviewXlsxAsync("Y8",
            new[] { "device_employee_code", "event_time", "direction" },
            new[] { new[] { "M-Y8", "2026-12-05 08:00", "in" } }, mapping);

        Assert.True(preview.HasErrors);
        Assert.NotEmpty(preview.Errors);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ImportService().ExecuteAsync(device, preview));
        Assert.Empty(await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId));

        // سطر بوقت غير صالح: خطأ مرقم بالسطر (سطر 2) وبلا كتابة.
        var badRowMapping = new Dictionary<string, string>
        {
            ["device_employee_code"] = "device_employee_code",
            ["event_time"] = "event_time",
            ["direction"] = "direction"
        };
        var badPreview = await PreviewXlsxAsync("Y8b",
            new[] { "device_employee_code", "event_time", "direction" },
            new[] { new[] { "M-Y8", "ليس وقتاً", "in" } }, badRowMapping);
        Assert.True(badPreview.HasErrors);
        Assert.Equal(2, Assert.Single(badPreview.Errors).Row);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ImportService().ExecuteAsync(device, badPreview));
    }

    [Fact]
    public async Task Import_profile_mapping_is_saved_and_reloaded()
    {
        var (device, _, _) = await SetupAsync("Y9");
        var actor = await _db.AdminActorAsync();
        await DeviceRepo().UpsertImportProfileAsync(new AttendanceImportProfile
        {
            Id = Guid.NewGuid(),
            DeviceId = device.Id,
            Name = "افتراضي",
            Mapping = new Dictionary<string, string>
            {
                ["device_employee_code"] = "كود الموظف",
                ["event_time"] = "الوقت",
                ["direction"] = "الاتجاه"
            },
            IsDefault = true
        }, actor.UserId);

        var profiles = await DeviceRepo().ListImportProfilesAsync(device.Id);
        var profile = Assert.Single(profiles);
        Assert.Equal("الوقت", profile.Mapping["event_time"]);
        Assert.True(profile.IsDefault);
    }

    [Fact]
    public async Task Template_bytes_parse_back_with_canonical_headers_and_example_rows()
    {
        var bytes = await AttendanceFileImportService.BuildTemplateAsync();
        Assert.True(bytes.Length > 0);
        await using var stream = new MemoryStream(bytes);
        using var workbook = new XLWorkbook(stream);
        var sheet = workbook.Worksheets.First();
        var headers = sheet.Row(1).CellsUsed().Select(c => c.GetString()).ToArray();
        Assert.Equal(new[]
            { "device_employee_code", "event_time", "direction", "device_record_no" }, headers);
        Assert.Equal("EMP-101", sheet.Cell(2, 1).GetString());
        Assert.Equal("in", sheet.Cell(2, 3).GetString());

        // القالب نفسه يُعايَن بلا أخطاء بالربط الافتراضي.
        var mapping = AttendanceFileImportService.SuggestMapping(headers);
        await using var input = new MemoryStream(bytes);
        var preview = await ImportService().PreviewAsync(input, "template.xlsx", mapping);
        Assert.False(preview.HasErrors);
        Assert.Equal(2, preview.ValidEvents.Count);
    }

    [Fact]
    public async Task Excel_numeric_serial_time_is_parsed()
    {
        var (device, _, employeeId) = await SetupAsync("Y10");
        await using var output = new MemoryStream();
        await using (var writer = new XlsxStreamWriter(output, new[] { "attendance" }))
        {
            await writer.StartSheetAsync(0);
            await writer.WriteHeaderAsync(new[] { "device_employee_code", "event_time", "direction" });
            var serialIn = (new DateTime(2026, 12, 5, 8, 0, 0) - new DateTime(1899, 12, 30)).TotalDays;
            var serialOut = (new DateTime(2026, 12, 5, 16, 30, 0) - new DateTime(1899, 12, 30)).TotalDays;
            await writer.WriteRowAsync(new[]
            {
                XlsxCell.FromText("M-Y10"),
                XlsxCell.FromDateTime(serialIn),
                XlsxCell.FromText("in")
            });
            await writer.WriteRowAsync(new[]
            {
                XlsxCell.FromText("M-Y10"),
                XlsxCell.FromDateTime(serialOut),
                XlsxCell.FromText("out")
            });
            await writer.EndSheetAsync();
        }
        var mapping = new Dictionary<string, string>
        {
            ["device_employee_code"] = "device_employee_code",
            ["event_time"] = "event_time",
            ["direction"] = "direction"
        };
        await using var input = new MemoryStream(output.ToArray());
        var preview = await ImportService().PreviewAsync(input, "serial.xlsx", mapping);
        Assert.False(preview.HasErrors);
        Assert.Equal(2, preview.ValidEvents.Count);
        await ImportService().ExecuteAsync(device, preview);
        var row = Assert.Single(await OperationsRepo().ListAttendanceAsync(
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5), employeeId));
        Assert.Equal(8.5m, row.WorkedHours);
    }
}
