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
            new DateOnly(2026, 12, 6), new[] { employeeId }, actor.UserId);
        Assert.Equal("approved", (await DayAsync(employeeId, 5))!.Status);
        var unapproved = await Corrections().UnapproveAsync(new DateOnly(2026, 12, 5),
            new DateOnly(2026, 12, 6), new[] { employeeId }, "تصحيح", actor);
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
            new DateOnly(2026, 12, 5), new[] { employeeId }, actor.UserId);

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

    [Fact]
    public async Task Recompute_clears_side_without_accepted_punch()
    {
        var (device, employeeId, actor) = await SetupAsync("B4");

        // يوم خام بوقتين قديمين (بقية دفعة ملغاة) وبصمة دخول واحدة مقبولة:
        // وقت الخروج يُفرَّغ فيظهر اليوم ناقصاً، لا وقتين كاملين بساعات صفر.
        await Operations().UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId,
            WorkDate = new DateOnly(2026, 12, 15), WorkedHours = 0m,
            CheckIn = new TimeOnly(14, 43), CheckOut = new TimeOnly(19, 56),
            Status = "raw"
        });
        await Ingest().IngestAsync(device, new[] { Ev("M-B4", 15, 14, "in") });
        var inOnly = await DayAsync(employeeId, 15);
        Assert.Equal(new TimeOnly(14, 0), inOnly!.CheckIn);
        Assert.Null(inOnly.CheckOut);
        Assert.Equal(0m, inOnly.WorkedHours);

        // والعكس: بصمة خروج واحدة تفرّغ وقت الدخول القديم.
        await Operations().UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId,
            WorkDate = new DateOnly(2026, 12, 16), WorkedHours = 0m,
            CheckIn = new TimeOnly(10, 21), CheckOut = new TimeOnly(23, 32),
            Status = "raw"
        });
        await Ingest().IngestAsync(device, new[] { Ev("M-B4", 16, 23, "out") });
        var outOnly = await DayAsync(employeeId, 16);
        Assert.Null(outOnly!.CheckIn);
        Assert.Equal(new TimeOnly(23, 0), outOnly.CheckOut);
        Assert.Equal(0m, outOnly.WorkedHours);

        // حذف بصمة الخروج يفرّغ وقتها أيضاً ولا يبقيه معروضاً.
        await Ingest().IngestAsync(device,
            new[] { Ev("M-B4", 17, 8, "in"), Ev("M-B4", 17, 16, "out") });
        var punches = await Corrections().ListDayPunchesAsync(
            employeeId, new DateOnly(2026, 12, 17), actor);
        await Corrections().DeletePunchAsync(
            punches.Single(p => p.Direction == "out").Id, employeeId,
            new DateOnly(2026, 12, 17), "بصمة خاطئة", actor);
        var afterDelete = await DayAsync(employeeId, 17);
        Assert.Equal(new TimeOnly(8, 0), afterDelete!.CheckIn);
        Assert.Null(afterDelete.CheckOut);
        Assert.Equal(0m, afterDelete.WorkedHours);
    }

    [Fact]
    public async Task Cancel_batch_clears_its_journals()
    {
        var (device, employeeId, actor) = await SetupAsync("B5");
        var batch = new AttendanceImportBatch
        { Id = Guid.NewGuid(), DeviceId = device.Id, Source = "file", FileName = "b5.xlsx" };
        await Devices().CreateImportBatchAsync(batch, actor.UserId);
        var response = await Ingest().IngestAsync(device, new[]
        {
            Ev("M-B5", 5, 8, "in"), Ev("M-B5", 5, 16, "out"),
            Ev("M-B5", 6, 8, "in"), Ev("M-B5", 6, 16, "out")
        }, default, batch.Id);
        Assert.All(response.Results, r => Assert.True(r.Accepted));

        // يوم الدفعة صار معالَجاً بإضافي وغياب: إلغاء الدفعة يفرّغ يوميته
        // كلها ولا يبقي بقاياها معروضة.
        await Operations().UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = (await DayAsync(employeeId, 5))!.Id, EmployeeId = employeeId,
            WorkDate = new DateOnly(2026, 12, 5), WorkedHours = 8m,
            OvertimeHours = 2m, AbsenceHours = 1m,
            CheckIn = new TimeOnly(8, 0), CheckOut = new TimeOnly(16, 0),
            Status = "processed"
        });
        // ويوم آخر له بصمة دخول من خارج الدفعة: يبقى ويُعاد حسابه منها فقط.
        await Ingest().IngestAsync(device, new[] { Ev("M-B5", 6, 7, "in") });

        var cancelled = await Corrections().CancelBatchAsync(batch.Id, "ملف خاطئ", actor);
        Assert.Equal(4, cancelled);
        Assert.Null(await DayAsync(employeeId, 5));
        var remaining = await DayAsync(employeeId, 6);
        Assert.NotNull(remaining);
        Assert.Equal(new TimeOnly(7, 0), remaining!.CheckIn);
        Assert.Null(remaining.CheckOut);
        Assert.Equal(0m, remaining.WorkedHours);
    }

    [Fact]
    public async Task Employee_filter_single_multi_and_all_scope_rows_approve_unapprove()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("COR-F1", "فرع فلترة الحضور");
        var ids = new List<Guid>();
        for (var i = 1; i <= 3; i++)
        {
            var employeeId = Guid.CreateVersion7();
            await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
            {
                Code = "COR-F-E" + i, NameAr = "موظف فلترة " + i, BranchId = branch
            }, actor.UserId);
            ids.Add(employeeId);
            await Operations().UpsertAttendanceAsync(new PayrollAttendanceDaily
            {
                Id = Guid.NewGuid(), EmployeeId = employeeId,
                WorkDate = new DateOnly(2026, 12, 8), WorkedHours = 8m,
                CheckIn = new TimeOnly(9, 0), CheckOut = new TimeOnly(17, 0),
                Status = "processed"
            });
        }
        var day = new DateOnly(2026, 12, 8);

        // واحد مختار = هو فقط، واثنان = الاثنان، وفارغ (الكل) = الثلاثة.
        var single = await Operations().ListAttendanceDaysAsync(day, day, branch, new[] { ids[0] });
        Assert.Equal(ids[0], Assert.Single(single).EmployeeId);
        var multi = await Operations().ListAttendanceDaysAsync(day, day, branch,
            new[] { ids[0], ids[2] });
        Assert.Equal(2, multi.Count);
        Assert.DoesNotContain(multi, r => r.EmployeeId == ids[1]);
        var all = await Operations().ListAttendanceDaysAsync(day, day, branch, Array.Empty<Guid>());
        Assert.Equal(3, all.Count);

        // الاعتماد والتراجع بنفس نطاق الفلترة المعروض.
        Assert.Equal(1, await Operations().ApproveAttendanceAsync(
            day, day, new[] { ids[1] }, actor.UserId, branch));
        Assert.Equal("approved", (await DayAsync(ids[1], 8))!.Status);
        Assert.Equal("processed", (await DayAsync(ids[0], 8))!.Status);
        Assert.Equal(2, await Operations().ApproveAttendanceAsync(
            day, day, Array.Empty<Guid>(), actor.UserId, branch));
        Assert.Equal(2, await Corrections().UnapproveAsync(day, day,
            new[] { ids[0], ids[2] }, "تصحيح", actor, branch));
        Assert.Equal("processed", (await DayAsync(ids[0], 8))!.Status);
        Assert.Equal("approved", (await DayAsync(ids[1], 8))!.Status);
    }
}
