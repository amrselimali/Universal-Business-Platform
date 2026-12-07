using Ubp.Application.Services;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>اختبارات قواعد الوردية (بند 11.2): تأخير/غياب/إضافي والوردية الليلية.</summary>
public sealed class PayrollShiftTests
{
    [Fact]
    public void ShiftInsideOneDayComputesScheduledMinutesMinusBreak()
    {
        var shift = new AttendanceShift
        {
            StartTime = "09:00", EndTime = "17:00", BreakMinutes = 60
        };

        Assert.Equal(420, shift.ScheduledMinutes);
    }

    [Fact]
    public void NightShiftCrossingMidnightCountsAsOneShift()
    {
        var shift = new AttendanceShift
        {
            StartTime = "22:00", EndTime = "06:00", CrossesMidnight = true, BreakMinutes = 30
        };

        Assert.Equal(450, shift.ScheduledMinutes);
    }

    [Fact]
    public void ShortageUpToGraceIsNotAbsence()
    {
        var (absence, overtime) = PayrollShiftService.Compute(480, 470, 15, 0);

        Assert.Equal(0m, absence);
        Assert.Equal(0m, overtime);
    }

    [Fact]
    public void ShortageBeyondGraceBecomesAbsenceHours()
    {
        var (absence, overtime) = PayrollShiftService.Compute(480, 390, 10, 0);

        Assert.Equal(1.33m, absence);
        Assert.Equal(0m, overtime);
    }

    [Fact]
    public void ExtraTimeBeforeOvertimeThresholdIsIgnored()
    {
        var (absence, overtime) = PayrollShiftService.Compute(480, 500, 0, 30);

        Assert.Equal(0m, absence);
        Assert.Equal(0m, overtime);
    }

    [Fact]
    public void ExtraTimeBeyondThresholdBecomesOvertime()
    {
        var (absence, overtime) = PayrollShiftService.Compute(480, 600, 0, 30);

        Assert.Equal(0m, absence);
        Assert.Equal(1.5m, overtime);
    }

    [Fact]
    public void ShiftWithoutScheduleProducesNoAdjustments()
    {
        var (absence, overtime) = PayrollShiftService.Compute(0, 600, 0, 0);

        Assert.Equal(0m, absence);
        Assert.Equal(0m, overtime);
    }

    // -- أساسا الحساب (0273): التأخير والغياب مستقلان عن الإضافي ------------------

    [Fact]
    public void Calculation_bases_default_to_the_shift_timing()
    {
        var shift = new AttendanceShift();

        Assert.Equal(AttendanceShiftBases.Shift, shift.LateBasis);
        Assert.Equal(AttendanceShiftBases.Shift, shift.OvertimeBasis);
        Assert.Equal(AttendanceShiftBases.Shift, AttendanceShiftBases.Normalize(null));
        Assert.Equal(AttendanceShiftBases.Shift, AttendanceShiftBases.Normalize("غير معروف"));
        Assert.False(AttendanceShiftBases.UsesAppointments("shift"));
        Assert.True(AttendanceShiftBases.UsesAppointments("APPOINTMENTS"));
    }

    [Fact]
    public void Shift_basis_ignores_employee_appointments_for_both_calculations()
    {
        var shift = new AttendanceShift
        {
            StartTime = "09:00", EndTime = "17:00", BreakMinutes = 60
        };

        // 4 ساعات مواعيد لا تغيّر المجدول: 420 دقيقة من توقيت الوردية للاثنين.
        Assert.Equal(420, PayrollShiftService.ResolveLateMinutes(shift, 240));
        Assert.Equal(420, PayrollShiftService.ResolveOvertimeMinutes(shift, 240));
    }

    [Fact]
    public void Late_basis_uses_appointments_while_overtime_stays_on_shift_hours()
    {
        var shift = new AttendanceShift
        {
            StartTime = "09:00", EndTime = "17:00", BreakMinutes = 60,
            GraceMinutes = 0, OvertimeAfterMinutes = 0,
            LateBasis = AttendanceShiftBases.Appointments,
            OvertimeBasis = AttendanceShiftBases.Shift
        };
        var late = PayrollShiftService.ResolveLateMinutes(shift, 240);
        var overtime = PayrollShiftService.ResolveOvertimeMinutes(shift, 240);

        Assert.Equal(240, late);       // التأخير على مواعيد الموظف (4 ساعات)
        Assert.Equal(420, overtime);   // الإضافي على ساعات الوردية (7 ساعات)

        // عمل 480 دقيقة: لا غياب، والإضافي 480 − 420 = 60 دقيقة = ساعة.
        var (absence, over) = PayrollShiftService.Compute(late, overtime, 480, 0, 0);
        Assert.Equal(0m, absence);
        Assert.Equal(1m, over);

        // عمل 180 دقيقة: غياب 240 − 180 = 60 دقيقة = ساعة، بلا إضافي.
        var (absence2, over2) = PayrollShiftService.Compute(late, overtime, 180, 0, 0);
        Assert.Equal(1m, absence2);
        Assert.Equal(0m, over2);
    }

    [Fact]
    public void Overtime_basis_uses_appointments_while_lateness_stays_on_shift_hours()
    {
        var shift = new AttendanceShift
        {
            StartTime = "09:00", EndTime = "17:00", BreakMinutes = 60,
            GraceMinutes = 15, OvertimeAfterMinutes = 30,
            LateBasis = AttendanceShiftBases.Shift,
            OvertimeBasis = AttendanceShiftBases.Appointments
        };
        var late = PayrollShiftService.ResolveLateMinutes(shift, 240);
        var overtime = PayrollShiftService.ResolveOvertimeMinutes(shift, 240);

        Assert.Equal(420, late);
        Assert.Equal(240, overtime);

        // عمل 300 دقيقة: الإضافي بعد المواعيد = 300 − 240 − 30 = 30 دقيقة = نصف ساعة،
        // والغياب يظل على ساعات الوردية = 420 − 15 سماح − 300 = 105 دقيقة = 1.75 ساعة.
        var (absence, over) = PayrollShiftService.Compute(late, overtime, 300,
            shift.GraceMinutes, shift.OvertimeAfterMinutes);
        Assert.Equal(1.75m, absence);
        Assert.Equal(0.5m, over);
    }

    [Fact]
    public void A_zero_schedule_in_one_basis_cancels_only_that_part()
    {
        var shift = new AttendanceShift
        {
            LateBasis = AttendanceShiftBases.Appointments,
            OvertimeBasis = AttendanceShiftBases.Appointments
        };
        var scheduled = PayrollShiftService.ResolveLateMinutes(shift, 0);

        Assert.Equal(0, scheduled);
        var (absence, overtime) = PayrollShiftService.Compute(scheduled, scheduled, 480, 10, 15);
        Assert.Equal(0m, absence);
        Assert.Equal(0m, overtime);
    }
}
