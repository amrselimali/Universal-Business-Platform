using System.Net;
using System.Text;
using ClosedXML.Excel;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من AttendanceDeviceSyncImportTests — تقسيم لسقف 300 سطر (نفس الاختبارات، بلا تغيير).</summary>
public sealed partial class AttendanceDeviceSyncImportTests
{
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
