using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 1 — الحضور (0286) على قاعدة حقيقية بعد كل الترحيلات: حفظ قواعد
/// الوردية الجديدة وقراءتها، الحضور المعياري للفرع، افتراضي الفترة، سعر
/// الساعة/سماح الموظف، حالات البصمة الناقصة واعتماد استكمالها، التأخير
/// بوقت الوصول، والتطبيق داخل الدورة للورديات المفعّلة فقط.
/// </summary>
public sealed class PayrollAttendancePhase1DbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollAttendancePhase1DbTests(TestDb db) => _db = db;

    private PayrollShiftRepository ShiftRepo() => new(_db.Factory);
    private PayrollOperationsRepository OpsRepo() => new(_db.Factory);

    private PayrollShiftService ShiftService() => new(ShiftRepo(), OpsRepo(),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))));

    private async Task<(Guid BranchId, Guid EmployeeId)> EmployeeAsync(string code)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync(code, $"فرع {code}");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = $"{code}-1", NameAr = $"موظف {code}", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        return (branch, employeeId);
    }

    private static AttendanceShift Shift(string code) => new()
    {
        // وردية جديدة بمعرّف فارغ (اتفاق المستودع: غير الفارغ = تعديل).
        Id = Guid.Empty, Code = code, NameAr = $"وردية {code}",
        StartTime = "09:00", EndTime = "17:00", GraceMinutes = 10,
        OvertimeAfterMinutes = 15, IsActive = true
    };

    [Fact]
    public async Task Shift_phase1_rules_round_trip_and_period_defaults()
    {
        var shifts = ShiftRepo();
        var shift = Shift("P1A");
        shift.DayDeductionBasis = PayrollDayDeductionBases.FixedDivisor;
        shift.DayDeductionDivisor = 30m;
        shift.IncompletePunchEnabled = true;
        shift.IncompleteThresholdTime = "12:00";
        shift.ApplyRulesInCycle = true;
        shift.LatenessByArrivalEnabled = true;
        shift.OvertimeTier2ThresholdHours = 4m;
        shift.OvertimeTier2Multiplier = 2m;
        shift.RestDayAllowance = 2;
        shift.NoAttendanceAlertMode = PayrollNoAttendanceAlertModes.Warning;
        shift.PaidLeaveClearsAbsence = true;
        shift.Id = await shifts.UpsertAsync(shift);

        var saved = (await shifts.ListAsync()).Single(s => s.Id == shift.Id);
        Assert.Equal(PayrollDayDeductionBases.FixedDivisor, saved.DayDeductionBasis);
        Assert.Equal(30m, saved.DayDeductionDivisor);
        Assert.True(saved.IncompletePunchEnabled);
        Assert.Equal("12:00", saved.IncompleteThresholdTime);
        Assert.True(saved.ApplyRulesInCycle);
        Assert.True(saved.LatenessByArrivalEnabled);
        Assert.Equal(4m, saved.OvertimeTier2ThresholdHours);
        Assert.Equal(2m, saved.OvertimeTier2Multiplier);
        Assert.Equal(2, saved.RestDayAllowance);
        Assert.Equal(PayrollNoAttendanceAlertModes.Warning, saved.NoAttendanceAlertMode);
        Assert.True(saved.PaidLeaveClearsAbsence);

        var ops = OpsRepo();
        await ops.SavePeriodDefaultsAsync(new PayrollPeriodDefaults
            { IsEnabled = true, StartDay = 24, EndDay = 23 }, null);
        var defaults = await ops.GetPeriodDefaultsAsync();
        Assert.True(defaults.IsEnabled);
        Assert.Equal(24, defaults.StartDay);
        Assert.Equal(23, defaults.EndDay);
        // إعادة التعطيل حتى لا تؤثر على اختبارات أخرى تشارك القاعدة.
        await ops.SavePeriodDefaultsAsync(new PayrollPeriodDefaults(), null);
    }

    [Fact]
    public async Task Incomplete_case_suggested_then_approved_and_profile_fields()
    {
        var actor = await _db.AdminActorAsync();
        var (branch, employeeId) = await EmployeeAsync("P1B");
        var shifts = ShiftRepo();
        var shift = Shift("P1B");
        shift.IncompletePunchEnabled = true;
        shift.IncompleteThresholdTime = "12:00";
        shift.Id = await shifts.UpsertAsync(shift);
        await shifts.AssignAsync(new AttendanceShiftAssignment
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, ShiftId = shift.Id,
            EffectiveFrom = new DateOnly(2026, 3, 1)
        });

        var ops = OpsRepo();
        var workDate = new DateOnly(2026, 3, 10);
        await ops.UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, WorkDate = workDate,
            WorkedHours = 0m, CheckIn = new TimeOnly(9, 0), Status = "raw"
        });

        var service = ShiftService();
        var cases = await service.ListIncompleteCasesAsync(
            new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), branch, employeeId);
        var punchCase = Assert.Single(cases);
        Assert.Equal(8m, punchCase.StandardHours);
        Assert.Equal(PayrollIncompletePunch.DirectionIn, punchCase.SuggestedDirection);
        Assert.Equal(new TimeOnly(17, 0), punchCase.SuggestedCheckOut);

        await service.ApproveCompletionAsync(employeeId, workDate,
            punchCase.SuggestedCheckIn!.Value, punchCase.SuggestedCheckOut!.Value, actor);
        var day = Assert.Single(await ops.ListAttendanceAsync(workDate, workDate, employeeId));
        Assert.Equal(8m, day.WorkedHours);
        Assert.Equal(new TimeOnly(17, 0), day.CheckOut);
        Assert.Empty(await service.ListIncompleteCasesAsync(
            new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), branch, employeeId));

        // سعر الساعة الصريح وسماح التأخير في ملف الموظف.
        var foundation = new PayrollFoundationRepository(_db.Factory);
        await foundation.SaveProfileAsync(employeeId, new PayrollEmployeeProfileInput
        {
            Status = PayrollEmployeeStatuses.Incomplete,
            HourlyRate = 55.5m, LatenessGraceMinutes = 20
        });
        var profile = await foundation.GetProfileAsync(employeeId);
        Assert.Equal(55.5m, profile!.HourlyRate);
        Assert.Equal(20, profile.LatenessGraceMinutes);
        var (employeeBranch, grace) = await shifts.GetEmployeeArrivalContextAsync(employeeId);
        Assert.Equal(branch, employeeBranch);
        Assert.Equal(20, grace);
    }

    [Fact]
    public async Task Arrival_lateness_and_apply_in_cycle_only_when_enabled()
    {
        var actor = await _db.AdminActorAsync();
        var (branch, employeeId) = await EmployeeAsync("P1C");
        var shifts = ShiftRepo();
        await shifts.UpsertBranchStandardAsync(branch, "09:00", actor.UserId);
        var standard = (await shifts.ListBranchStandardsAsync())
            .Single(s => s.BranchId == branch);
        Assert.Equal("09:00", standard.StandardArrivalTime);

        var shift = Shift("P1C");
        shift.LatenessByArrivalEnabled = true;
        shift.ApplyRulesInCycle = true;
        shift.Id = await shifts.UpsertAsync(shift);
        await shifts.AssignAsync(new AttendanceShiftAssignment
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, ShiftId = shift.Id,
            EffectiveFrom = new DateOnly(2026, 4, 1)
        });

        // حضر 09:40 وخرج 18:00 (8.33 ساعة): نقص الساعات صفر تقريباً لكن
        // التأخير بالوصول 30 دقيقة بعد سماح 10 = 0.5 ساعة غياب.
        var ops = OpsRepo();
        var workDate = new DateOnly(2026, 4, 6);
        await ops.UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, WorkDate = workDate,
            WorkedHours = 8.33m, CheckIn = new TimeOnly(9, 40),
            CheckOut = new TimeOnly(18, 0), Status = "raw"
        });

        var service = ShiftService();
        var applied = await service.ApplyInCycleAsync(new[] { employeeId },
            new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 30), actor);
        Assert.Equal(1, applied);
        var day = Assert.Single(await ops.ListAttendanceAsync(workDate, workDate, employeeId));
        // (0295) التأخير صار عموداً مفصولاً: 0.5 ساعة تأخير والغياب صافي (صفر هنا)،
        // والمجموع هو نفسه الرقم المدمج القديم فلا يتغير أي مبلغ.
        Assert.Equal(0.5m, day.LateHours);
        Assert.Equal(0m, day.AbsenceHours);
        Assert.Equal("processed", day.Status);
    }

    [Fact]
    public async Task Apply_for_displayed_period_covers_branch_and_reports_skips()
    {
        var actor = await _db.AdminActorAsync();
        var (branch, firstId) = await EmployeeAsync("P1D");
        var secondId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(secondId, new EmployeeInput
        {
            Code = "P1E-1", NameAr = "موظف P1E", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var (otherBranch, otherId) = await EmployeeAsync("P1F");
        var shifts = ShiftRepo();
        var shift = Shift("P1D");
        shift.Id = await shifts.UpsertAsync(shift);
        foreach (var employeeId in new[] { firstId, otherId })
            await shifts.AssignAsync(new AttendanceShiftAssignment
            {
                Id = Guid.NewGuid(), EmployeeId = employeeId, ShiftId = shift.Id,
                EffectiveFrom = new DateOnly(2026, 5, 1)
            });

        var ops = OpsRepo();
        var from = new DateOnly(2026, 5, 1);
        var to = new DateOnly(2026, 5, 31);
        // الأول: يوم إضافي (10 ساعات) ويوم معتمد لا يُمسّ؛ الثاني بلا وردية؛
        // وموظف فرع آخر خارج نطاق العرض.
        await ops.UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = firstId, WorkDate = new DateOnly(2026, 5, 4),
            WorkedHours = 10m, CheckIn = new TimeOnly(9, 0),
            CheckOut = new TimeOnly(19, 0), Status = "raw"
        });
        await ops.UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = firstId, WorkDate = new DateOnly(2026, 5, 5),
            WorkedHours = 10m, CheckIn = new TimeOnly(9, 0),
            CheckOut = new TimeOnly(19, 0), Status = "approved"
        });
        await ops.UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = secondId, WorkDate = new DateOnly(2026, 5, 4),
            WorkedHours = 6m, CheckIn = new TimeOnly(9, 0),
            CheckOut = new TimeOnly(15, 0), Status = "raw"
        });
        await ops.UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = otherId, WorkDate = new DateOnly(2026, 5, 4),
            WorkedHours = 10m, CheckIn = new TimeOnly(9, 0),
            CheckOut = new TimeOnly(19, 0), Status = "raw"
        });

        var result = await ShiftService().ApplyForPeriodAsync(from, to, branch,
            Array.Empty<Guid>(), actor);
        Assert.Equal(1, result.AppliedDays);
        Assert.Equal(1, result.ApprovedSkippedDays);
        Assert.Equal(1, result.WithoutShiftDays);
        Assert.Equal(2, result.Employees);

        var first = await ops.ListAttendanceAsync(from, to, firstId);
        var appliedDay = first.Single(day => day.WorkDate == new DateOnly(2026, 5, 4));
        Assert.Equal(1.75m, appliedDay.OvertimeHours);
        Assert.Equal("processed", appliedDay.Status);
        var approvedDay = first.Single(day => day.WorkDate == new DateOnly(2026, 5, 5));
        Assert.Equal(0m, approvedDay.OvertimeHours);
        Assert.Equal("approved", approvedDay.Status);
        var other = Assert.Single(await ops.ListAttendanceAsync(from, to, otherId));
        Assert.Equal(0m, other.OvertimeHours);
        Assert.Equal("raw", other.Status);
        Assert.NotEqual(branch, otherBranch);
    }

    [Fact]
    public async Task Weekend_attendance_is_overtime_once_not_twice()
    {
        var actor = await _db.AdminActorAsync();
        var (_, employeeId) = await EmployeeAsync("P1G");
        var shifts = ShiftRepo();
        var shift = Shift("P1G");
        shift.WeekendAsOvertime = true;
        shift.WeekendDays = "Friday";
        shift.Id = await shifts.UpsertAsync(shift);
        await shifts.AssignAsync(new AttendanceShiftAssignment
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, ShiftId = shift.Id,
            EffectiveFrom = new DateOnly(2026, 6, 1)
        });

        // جمعة 2026-06-05: حضور 12:05–21:00 = 8.92 ساعة فوق وردية 8 ساعات.
        // حضور العطلة كله إضافي عطلة مرة واحدة (8.92)، والزيادة فوق الوردية
        // لا تُحسب إضافياً عادياً فوقها ثانية.
        var ops = OpsRepo();
        var workDate = new DateOnly(2026, 6, 5);
        await ops.UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, WorkDate = workDate,
            WorkedHours = 8.92m, CheckIn = new TimeOnly(12, 5),
            CheckOut = new TimeOnly(21, 0), Status = "raw"
        });

        var applied = await ShiftService().ApplyAsync(employeeId,
            new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30), actor);
        Assert.Equal(1, applied);
        var day = Assert.Single(await ops.ListAttendanceAsync(workDate, workDate, employeeId));
        Assert.Equal(8.92m, day.WeekendOvertimeHours);
        Assert.Equal(0m, day.OvertimeHours);
        Assert.Equal(0m, day.AbsenceHours);
        Assert.Equal(0m, day.LateHours);
        Assert.Equal("processed", day.Status);
    }
}
