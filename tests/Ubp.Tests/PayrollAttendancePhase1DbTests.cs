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
}
