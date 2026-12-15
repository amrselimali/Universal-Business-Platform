using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تصحيحات استيراد البصمة (0292): إلغاء دفعة، حذف بصمة/يوم، تعديل يوم/فترة،
/// تراجع اعتماد، وإعادة رفع على يوم معتمد (رفض صريح) أو معالَج (عودة لخام).
/// </summary>
public sealed class AttendanceCorrectionDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public AttendanceCorrectionDbTests(TestDb db) => _db = db;

    private AttendanceDeviceRepository Devices() => new(_db.Factory);
    private PayrollOperationsRepository Operations() => new(_db.Factory);
    private AttendanceIngestService Ingest() => new(Devices(), Operations());
    private AttendanceCorrectionService Corrections() => new(
        Devices(), Operations(), Ingest(), _db.Permissions(), new AuditService(_db.AuditRepo));

    private async Task<(AttendanceDevice Device, Guid EmployeeId, ActorContext Actor)>
        SetupAsync(string tag)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("COR-" + tag, "فرع تصحيح البصمة " + tag);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "COR-E-" + tag, NameAr = "موظف التصحيح " + tag, BranchId = branch
        }, actor.UserId);
        var (device, _) = await Ingest().CreateDeviceAsync(
            "COR-DEV-" + tag, "ماكينة التصحيح " + tag, branch, actor.UserId);
        await Devices().UpsertMappingAsync(device.Id, "M-" + tag, employeeId, actor.UserId);
        return (device, employeeId, actor);
    }

    private static CanonicalAttendanceEvent Ev(string code, int day, int hour, string dir) => new()
    {
        DeviceEmployeeCode = code,
        EventTime = new DateTimeOffset(2026, 12, day, hour, 0, 0, TimeSpan.FromHours(2)),
        Direction = dir
    };

    private async Task<PayrollAttendanceDaily?> DayAsync(Guid employeeId, int day) =>
        (await Operations().ListAttendanceAsync(
            new DateOnly(2026, 12, day), new DateOnly(2026, 12, day), employeeId))
        .SingleOrDefault();

    [Fact]
    public async Task Cancel_batch_removes_days_and_reimport_works()
    {
        var (device, employeeId, actor) = await SetupAsync("B1");
        var batch = new AttendanceImportBatch
        { Id = Guid.NewGuid(), DeviceId = device.Id, Source = "file", FileName = "b1.xlsx" };
        await Devices().CreateImportBatchAsync(batch, actor.UserId);
        var events = new[] { Ev("M-B1", 5, 8, "in"), Ev("M-B1", 5, 16, "out") };
        var response = await Ingest().IngestAsync(device, events, default, batch.Id);
        Assert.All(response.Results, r => Assert.True(r.Accepted));
        Assert.NotNull(await DayAsync(employeeId, 5));

        var cancelled = await Corrections().CancelBatchAsync(batch.Id, "ملف خاطئ", actor);
        Assert.Equal(2, cancelled);
        Assert.Null(await DayAsync(employeeId, 5));
        Assert.Equal("cancelled", (await Devices().GetImportBatchAsync(batch.Id))!.Status);

        // إعادة رفع نفس الملف بعد الإلغاء تعمل (لا يحجبها منع التكرار).
        var again = await Ingest().IngestAsync(device, events);
        Assert.All(again.Results, r => Assert.True(r.Accepted));
        Assert.Equal(8m, (await DayAsync(employeeId, 5))!.WorkedHours);
    }

    [Fact]
    public async Task Delete_punch_and_day_and_edit_range_and_unapprove()
    {
        var (device, employeeId, actor) = await SetupAsync("B2");
        await Ingest().IngestAsync(device,
            new[] { Ev("M-B2", 5, 8, "in"), Ev("M-B2", 5, 16, "out"), Ev("M-B2", 6, 8, "in") });

        // حذف بصمة الخروج: اليوم يبقى بلا ساعات مكتملة.
        var punches = await Corrections().ListDayPunchesAsync(
            employeeId, new DateOnly(2026, 12, 5), actor);
        Assert.Equal(2, punches.Count);
        await Corrections().DeletePunchAsync(
            punches.Single(p => p.Direction == "out").Id, employeeId,
            new DateOnly(2026, 12, 5), "بصمة خاطئة", actor);
        Assert.Equal(0m, (await DayAsync(employeeId, 5))!.WorkedHours);

        // تعديل فترة يومين بالوقتين.
        var edited = await Corrections().EditRangeAsync(employeeId,
            new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 6),
            new TimeOnly(9, 0), new TimeOnly(17, 0), actor);
        Assert.Equal(2, edited);
        Assert.Equal(8m, (await DayAsync(employeeId, 6))!.WorkedHours);
        Assert.Equal("processed", (await DayAsync(employeeId, 6))!.Status);

        // اعتماد ثم تراجع عنه ثم حذف يوم.
        await Operations().ApproveAttendanceAsync(new DateOnly(2026, 12, 5),
            new DateOnly(2026, 12, 6), employeeId, actor.UserId);
        Assert.Equal("approved", (await DayAsync(employeeId, 5))!.Status);
        var unapproved = await Corrections().UnapproveAsync(new DateOnly(2026, 12, 5),
            new DateOnly(2026, 12, 6), employeeId, "تصحيح", actor);
        Assert.Equal(2, unapproved);
        Assert.Equal("processed", (await DayAsync(employeeId, 5))!.Status);

        await Corrections().DeleteDayAsync(employeeId, new DateOnly(2026, 12, 6),
            "يوم خاطئ", actor);
        Assert.Null(await DayAsync(employeeId, 6));
        Assert.Empty(await Devices().ListDayPunchesAsync(employeeId, new DateOnly(2026, 12, 6)));
    }

    [Fact]
    public async Task Reimport_on_approved_day_rejected_and_processed_day_reopens()
    {
        var (device, employeeId, actor) = await SetupAsync("B3");
        await Ingest().IngestAsync(device,
            new[] { Ev("M-B3", 5, 8, "in"), Ev("M-B3", 5, 16, "out") });
        await Operations().ApproveAttendanceAsync(new DateOnly(2026, 12, 5),
            new DateOnly(2026, 12, 5), employeeId, actor.UserId);

        // إعادة رفع بحدث جديد على يوم معتمد: رفض صريح واليومية لا تتغير.
        var locked = await Ingest().IngestAsync(device, new[] { Ev("M-B3", 5, 18, "out") });
        var item = Assert.Single(locked.Results);
        Assert.False(item.Accepted);
        Assert.Equal(AttendanceIngestReasons.AttendanceDayLocked, item.Reason);
        Assert.Equal(8m, (await DayAsync(employeeId, 5))!.WorkedHours);
        Assert.Equal("approved", (await DayAsync(employeeId, 5))!.Status);

        // حذف يوم معتمد ممنوع حتى التراجع عن الاعتماد.
        await Assert.ThrowsAnyAsync<Exception>(() => Corrections().DeleteDayAsync(
            employeeId, new DateOnly(2026, 12, 5), "حذف", actor));

        // يوم معالَج تغيّرت ساعاته بإعادة الرفع يعود خاماً مع سبب صريح.
        await Corrections().EditDayAsync(employeeId, new DateOnly(2026, 12, 7),
            new TimeOnly(9, 0), new TimeOnly(17, 0), actor);
        var reopened = await Ingest().IngestAsync(device,
            new[] { Ev("M-B3", 7, 7, "in"), Ev("M-B3", 7, 19, "out") });
        Assert.Contains(reopened.Results,
            r => r.Reason == AttendanceIngestReasons.AcceptedDayReopened);
        var day = await DayAsync(employeeId, 7);
        Assert.Equal("raw", day!.Status);
        Assert.Equal(12m, day.WorkedHours);
    }
}
