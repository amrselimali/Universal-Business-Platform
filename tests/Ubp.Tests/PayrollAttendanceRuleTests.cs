using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// قاعدة خصم الغياب والإضافي صارت للأسعار والتقويم فقط (0275)، وكل قواعد الحساب
/// (الأساسان، حضور العطلة ومعاملها، «لا يوجد إضافي»، «لا يوجد خصم تأخيرات») على
/// الوردية — وهنا نتحقق من التسعير عبر نفس دالة بناء المدخلات المستخدمة في التشغيل
/// والمحاكاة، ومن غياب المفاتيح من قاعدة الحضور.
/// </summary>
public sealed class PayrollAttendanceRuleTests
{
    private const decimal Gross = 8000m;   // 8000 ÷ 30 ÷ 8 = 33.3333.. أجر ساعة
    private const decimal Hourly = Gross / 30m / 8m;

    private static readonly DateOnly Friday = new(2026, 12, 11);
    private static readonly DateOnly Monday = new(2026, 12, 14);

    private static PayrollAttendanceSettings Settings() => new()
    {
        AbsenceDeductionEnabled = true,
        AbsenceBasis = PayrollAttendanceBases.Gross,
        HoursPerDay = 8m,
        OvertimeMultiplier = 1.5m,
        ProrationMethod = PayrollProrationMethods.Calendar,
        WeekendDays = "Friday,Saturday"
    };

    /// <summary>يوم يومية: ساعات العمل/الإضافي/الغياب + لقطة ساعات العطلة ومعاملها (0275).</summary>
    private static PayrollAttendanceDaily Day(DateOnly date, decimal worked,
        decimal overtime = 0m, decimal absence = 0m,
        decimal weekendHours = 0m, decimal weekendMultiplier = 1m) => new()
        {
            Id = Guid.NewGuid(), EmployeeId = Guid.NewGuid(), WorkDate = date,
            WorkedHours = worked, OvertimeHours = overtime, AbsenceHours = absence,
            WeekendOvertimeHours = weekendHours, WeekendOvertimeMultiplier = weekendMultiplier,
            Status = "processed"
        };

    private static Dictionary<string, decimal> Build(PayrollAttendanceSettings settings,
        IReadOnlyList<PayrollAttendanceDaily> attendance,
        IReadOnlyList<PayrollItem>? items = null,
        IReadOnlyList<PayrollAdjustment>? adjustments = null) =>
        PayrollInputsBuilder.BuildInputs(Gross, null, 30, settings, items ?? Array.Empty<PayrollItem>(),
            attendance, adjustments ?? Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>()).Values;

    [Fact]
    public void Weekend_multiplier_resolves_double_overtime_or_none()
    {
        Assert.Equal(2m, PayrollWeekendMultiplierModes.Resolve(
            PayrollWeekendMultiplierModes.Double, 1.5m));
        Assert.Equal(1.5m, PayrollWeekendMultiplierModes.Resolve(
            PayrollWeekendMultiplierModes.Overtime, 1.5m));
        Assert.Equal(1m, PayrollWeekendMultiplierModes.Resolve(
            PayrollWeekendMultiplierModes.Normal, 1.5m));
        // قيمة غير معروفة تعود إلى «2» (الافتراضي).
        Assert.Equal(2m, PayrollWeekendMultiplierModes.Resolve("غير معروف", 1.5m));
        Assert.False(PayrollWeekendMultiplierModes.IsValid("2"));
    }

    [Fact]
    public void Shift_rules_default_to_enabled_shift_timing_bases()
    {
        var shift = new AttendanceShift();

        Assert.Equal(AttendanceShiftBases.Shift, shift.LateBasis);
        Assert.Equal(AttendanceShiftBases.Shift, shift.OvertimeBasis);
        Assert.False(shift.WeekendAsOvertime);
        Assert.Equal(PayrollWeekendMultiplierModes.Double, shift.WeekendMultiplierMode);
        Assert.True(shift.OvertimeEnabled);
        Assert.True(shift.LatenessDeductionEnabled);
    }

    [Fact]
    public void Attendance_rule_no_longer_carries_overtime_or_weekend_switches()
    {
        // كل قواعد الحساب على الوردية — والقاعدة للأسعار/التقويم فقط (0275).
        Assert.Null(typeof(PayrollAttendanceSettings).GetProperty("WeekendAsOvertime"));
        Assert.Null(typeof(PayrollAttendanceSettings).GetProperty("WeekendMultiplierMode"));
        Assert.Null(typeof(PayrollAttendanceSettings).GetProperty("OvertimeEnabled"));
        Assert.Null(typeof(PayrollAttendanceSettings).GetProperty("LatenessDeductionEnabled"));
    }

    [Fact]
    public void Weekend_hours_are_priced_with_the_recorded_multiplier()
    {
        // لقطة الوردية: 8 ساعات عطلة بمعامل 2.
        var doubled = Build(Settings(), new[] { Day(Friday, 8m, weekendHours: 8m, weekendMultiplier: 2m) });
        Assert.Equal(8m, doubled["OVERTIME_HOURS"]);
        Assert.Equal(decimal.Round(8m * Hourly * 2m, 2), doubled["OVERTIME_AMOUNT"]);

        // نفس الساعات بمعامل الإضافي (1.5) ثم بلا مضاعفة (1).
        var overtimeMode = Build(Settings(),
            new[] { Day(Friday, 8m, weekendHours: 8m, weekendMultiplier: 1.5m) });
        Assert.Equal(decimal.Round(8m * Hourly * 1.5m, 2), overtimeMode["OVERTIME_AMOUNT"]);

        var normalMode = Build(Settings(),
            new[] { Day(Friday, 8m, weekendHours: 8m, weekendMultiplier: 1m) });
        Assert.Equal(decimal.Round(8m * Hourly, 2), normalMode["OVERTIME_AMOUNT"]);
    }

    [Fact]
    public void Working_a_weekend_day_without_weekend_hours_stays_ordinary()
    {
        // وردية بلا «حضور العطلة إضافي»: لا ساعات عطلة على اليومية ⇒ لا إضافي.
        var inputs = Build(Settings(), new[] { Day(Friday, 8m) });

        Assert.Equal(0m, inputs["OVERTIME_AMOUNT"]);
        Assert.Equal(0m, inputs["OVERTIME_HOURS"]);
        Assert.Equal(8m, inputs["WORKED_HOURS"]);
    }

    [Fact]
    public void Absence_hours_are_read_as_recorded_by_the_shift_rule()
    {
        // الوردية هي من يصفّر الغياب عند «لا يوجد خصم تأخيرات» — والقاعدة تخصم ما وصلها.
        var inputs = Build(Settings(), new[] { Day(Monday, 4m, absence: 4m) });

        Assert.Equal(4m, inputs["ABSENCE_HOURS"]);
        Assert.Equal(decimal.Round(4m * Hourly, 2), inputs["ABSENCE_DEDUCTION"]);
    }

    [Fact]
    public void Absence_deduction_can_still_be_disabled_from_the_rule()
    {
        var settings = Settings();
        settings.AbsenceDeductionEnabled = false;

        var inputs = Build(settings, new[] { Day(Monday, 4m, absence: 4m) });

        Assert.Equal(4m, inputs["ABSENCE_HOURS"]);
        Assert.Equal(0m, inputs["ABSENCE_DEDUCTION"]);
    }

    [Fact]
    public void Normal_and_weekend_overtime_are_priced_separately()
    {
        // ساعتان إضافي في يوم عمل (×1.5) + 8 ساعات عطلة (×2).
        var inputs = Build(Settings(), new[]
        {
            Day(Monday, 8m, overtime: 2m),
            Day(Friday, 8m, weekendHours: 8m, weekendMultiplier: 2m)
        });

        Assert.Equal(10m, inputs["OVERTIME_HOURS"]);
        Assert.Equal(decimal.Round((2m * 1.5m + 8m * 2m) * Hourly, 2), inputs["OVERTIME_AMOUNT"]);
    }

    [Fact]
    public void Shift_policy_resolves_all_rules_and_derives_hours_per_day()
    {
        var shift = new AttendanceShift
        {
            StartTime = "09:00", EndTime = "17:00", BreakMinutes = 60,
            AbsenceDeductionEnabled = false,
            AbsenceBasis = PayrollAttendanceBases.Insurable,
            OvertimeMultiplier = 1.75m,
            ProrationMethod = PayrollProrationMethods.WorkingDays,
            WeekendDays = "Friday"
        };

        var settings = PayrollShiftPolicies.ResolveSettings(shift);

        Assert.False(settings.AbsenceDeductionEnabled);
        Assert.Equal(PayrollAttendanceBases.Insurable, settings.AbsenceBasis);
        Assert.Equal(7m, settings.HoursPerDay);   // (17:00 − 09:00 − 60 دقيقة) ÷ 60
        Assert.Equal(1.75m, settings.OvertimeMultiplier);
        Assert.Equal(PayrollProrationMethods.WorkingDays, settings.ProrationMethod);
        Assert.Equal("Friday", settings.WeekendDays);
    }

    [Fact]
    public void Employee_without_a_shift_assignment_gets_the_default_policy()
    {
        var settings = PayrollShiftPolicies.ResolveSettings(null);

        Assert.True(settings.AbsenceDeductionEnabled);
        Assert.Equal(PayrollAttendanceBases.Gross, settings.AbsenceBasis);
        Assert.Equal(PayrollShiftPolicies.DefaultHoursPerDay, settings.HoursPerDay);
        Assert.Equal(1m, settings.OvertimeMultiplier);
        Assert.Equal(PayrollProrationMethods.Calendar, settings.ProrationMethod);
    }

    [Fact]
    public void Worked_hours_from_times_supports_day_and_night_shifts()
    {
        Assert.Equal(8m, PayrollAttendanceHours.FromTimes(new TimeOnly(9, 0), new TimeOnly(17, 0)));
        // دوام ليلي: الخروج قبل الدخول ⇒ +24 ساعة.
        Assert.Equal(8m, PayrollAttendanceHours.FromTimes(new TimeOnly(22, 0), new TimeOnly(6, 0)));
        Assert.Equal(0.5m, PayrollAttendanceHours.FromTimes(new TimeOnly(9, 0), new TimeOnly(9, 30)));
        Assert.Null(PayrollAttendanceHours.FromTimes(null, new TimeOnly(17, 0)));
        Assert.Null(PayrollAttendanceHours.FromTimes(new TimeOnly(9, 0), null));
    }

    [Fact]
    public void Attendance_day_row_computes_overtime_and_absence_days()
    {
        var row = new PayrollAttendanceDayRow
        {
            OvertimeHours = 2m, WeekendOvertimeHours = 3m,
            AbsenceHours = 9m, HoursPerDay = 8m
        };

        Assert.Equal(5m, row.TotalOvertimeHours);
        Assert.Equal(1.13m, row.AbsenceDays);   // 9 ÷ 8 = 1.125 → 1.13
    }

    [Fact]
    public void Manual_overtime_settlement_adds_above_the_computed_amount()
    {
        var overtimeItem = new PayrollItem { Id = Guid.NewGuid(), Code = "OVERTIME" };
        var manual = new[]
        {
            new PayrollAdjustment
            {
                Id = Guid.NewGuid(), PayrollItemId = overtimeItem.Id, Amount = 500m,
                IsTaxable = true, IsInsurable = true, Status = PayrollAdjustmentStatuses.Approved
            }
        };

        var inputs = Build(Settings(),
            new[] { Day(Friday, 8m, weekendHours: 8m, weekendMultiplier: 2m) },
            new[] { overtimeItem }, manual);

        // OVERTIME_AMOUNT هو المحسوب من الحضور وحده (8 س عطلة × 2 × الأجر
        // الساعي)، والتسوية 500 في مدخل البند لتُجمع فوقه في المنسّق.
        Assert.Equal(decimal.Round(8m * 2m * Hourly, 2), inputs["OVERTIME_AMOUNT"]);
        Assert.Equal(500m, inputs["OVERTIME"]);
    }
}
