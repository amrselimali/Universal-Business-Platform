using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 1 — الحضور (0286): استكمال البصمة الناقصة، أساس خصم اليوم،
/// شريحة الإضافي الثانية، سعر الساعة الصريح، عدّاد أيام الراحة، التأخير
/// بوقت الوصول، مسح غياب الإجازة المدفوعة، كشف بلا حضور، وافتراضي الفترة.
/// كل القواعد معطّلة افتراضياً — الاختبارات تثبت بقاء السلوك القائم بلا تفعيل.
/// </summary>
public sealed class PayrollAttendancePhase1Tests
{
    private static PayrollAttendanceSettings Settings() => new()
    {
        AbsenceDeductionEnabled = true,
        AbsenceBasis = PayrollAttendanceBases.Gross,
        HoursPerDay = 8m,
        OvertimeMultiplier = 1.5m,
        ProrationMethod = PayrollProrationMethods.Calendar,
        WeekendDays = "Friday,Saturday"
    };

    private static PayrollAttendanceDaily Day(decimal worked = 8m, decimal overtime = 0m,
        decimal absence = 0m, DateOnly? date = null) => new()
        {
            Id = Guid.NewGuid(), EmployeeId = Guid.NewGuid(),
            WorkDate = date ?? new DateOnly(2026, 12, 14),
            WorkedHours = worked, OvertimeHours = overtime, AbsenceHours = absence,
            Status = "processed"
        };

    private static Dictionary<string, decimal> Build(PayrollAttendanceSettings settings,
        IReadOnlyList<PayrollAttendanceDaily> attendance, int periodDays = 31,
        decimal gross = 31000m, decimal? hourlyRate = null) =>
        PayrollInputsBuilder.BuildInputs(gross, null, periodDays, settings,
            Array.Empty<PayrollItem>(), attendance, Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>(),
            explicitHourlyRate: hourlyRate).Values;

    [Fact]
    public void Defaults_preserve_existing_behavior()
    {
        var shift = new AttendanceShift();
        Assert.Equal(PayrollDayDeductionBases.PeriodDays, shift.DayDeductionBasis);
        Assert.False(shift.IncompletePunchEnabled);
        Assert.False(shift.ApplyRulesInCycle);
        Assert.False(shift.LatenessByArrivalEnabled);
        Assert.Null(shift.OvertimeTier2ThresholdHours);
        Assert.Equal(0, shift.RestDayAllowance);
        Assert.Equal(PayrollNoAttendanceAlertModes.Off, shift.NoAttendanceAlertMode);
        Assert.False(shift.PaidLeaveClearsAbsence);
        Assert.False(new PayrollPeriodDefaults().IsEnabled);
    }

    [Fact]
    public void Fixed_divisor_changes_day_deduction_basis()
    {
        // راتب 31000 وفترة 31 يوماً وغياب يوم (8 ساعات): بالمقسوم الفعلي
        // 31000/31 = 1000، وبمقسوم ثابت 30 يصبح 31000/30 = 1033.33.
        var attendance = new[] { Day(worked: 0m, absence: 8m) };
        Assert.Equal(1000m, Build(Settings(), attendance)["ABSENCE_DEDUCTION"]);

        var fixedDivisor = Settings();
        fixedDivisor.DayDeductionBasis = PayrollDayDeductionBases.FixedDivisor;
        fixedDivisor.DayDeductionDivisor = 30m;
        Assert.Equal(1033.33m, Build(fixedDivisor, attendance)["ABSENCE_DEDUCTION"]);

        // مقسوم ثابت بلا قيمة يقع على أيام الفترة (لا صفر ولا فشل).
        var missingDivisor = Settings();
        missingDivisor.DayDeductionBasis = PayrollDayDeductionBases.FixedDivisor;
        Assert.Equal(1000m, Build(missingDivisor, attendance)["ABSENCE_DEDUCTION"]);
    }

    [Fact]
    public void Explicit_hourly_rate_overrides_derivation_only_when_set()
    {
        var attendance = new[] { Day(worked: 0m, absence: 8m) };
        // سعر صريح 50: خصم 8 ساعات = 400 بدل المشتق 1000.
        Assert.Equal(400m, Build(Settings(), attendance, hourlyRate: 50m)["ABSENCE_DEDUCTION"]);
        Assert.Equal(1000m, Build(Settings(), attendance, hourlyRate: null)["ABSENCE_DEDUCTION"]);
        Assert.Equal(1000m, Build(Settings(), attendance, hourlyRate: 0m)["ABSENCE_DEDUCTION"]);
    }

    [Fact]
    public void Overtime_second_tier_prices_hours_after_threshold()
    {
        // أجر ساعة مشتق = 31000/31/8 = 125. إضافي 10 ساعات بمعامل 1.5 = 1875.
        var attendance = new[] { Day(overtime: 10m) };
        Assert.Equal(1875m, Build(Settings(), attendance)["OVERTIME_AMOUNT"]);

        // شريحة ثانية بعد 4 ساعات بمعامل 2: (4×1.5 + 6×2) × 125 = 2250.
        var tiered = Settings();
        tiered.OvertimeTier2ThresholdHours = 4m;
        tiered.OvertimeTier2Multiplier = 2m;
        Assert.Equal(2250m, Build(tiered, attendance)["OVERTIME_AMOUNT"]);
    }

    [Fact]
    public void Incomplete_punch_suggestion_uses_threshold_then_pattern()
    {
        // حد 12:00: بصمة 09:00 دخول فيُستكمل خروج 17:00 (8 ساعات قياسية).
        var morning = PayrollIncompletePunch.Suggest(new TimeOnly(9, 0), 480, 0,
            new TimeOnly(12, 0), null, null);
        Assert.Equal(PayrollIncompletePunch.DirectionIn, morning!.SuggestedDirection);
        Assert.Equal(new TimeOnly(17, 0), morning.SuggestedCheckOut);

        // بصمة 17:30 بعد الحد خروج فيُستكمل دخول 09:30.
        var evening = PayrollIncompletePunch.Suggest(new TimeOnly(17, 30), 480, 0,
            new TimeOnly(12, 0), null, null);
        Assert.Equal(PayrollIncompletePunch.DirectionOut, evening!.SuggestedDirection);
        Assert.Equal(new TimeOnly(9, 30), evening.SuggestedCheckIn);

        // بلا حد: نمط الموظف (دخول معتاد 08:00 وخروج 16:00) وبصمة 15:40 أقرب للخروج.
        var pattern = PayrollIncompletePunch.Suggest(new TimeOnly(15, 40), 480, 0,
            null, new TimeOnly(8, 0), new TimeOnly(16, 0));
        Assert.Equal(PayrollIncompletePunch.DirectionOut, pattern!.SuggestedDirection);
        Assert.Equal("pattern", pattern.ReasonCode);

        // بلا ساعات قياسية لا اقتراح — يلزم وقت فعلي.
        Assert.Null(PayrollIncompletePunch.Suggest(new TimeOnly(9, 0), 0, 0,
            new TimeOnly(12, 0), null, null));
    }

    [Fact]
    public void Arrival_lateness_uses_standard_and_grace()
    {
        // وصول 09:40 ومعياري 09:00 وسماح 10 = تأخير 30 دقيقة.
        Assert.Equal(30, PayrollArrivalLateness.LateMinutes(
            new TimeOnly(9, 40), new TimeOnly(9, 0), 10, 480));
        // وصول قبل المعياري أو داخل السماح = صفر.
        Assert.Equal(0, PayrollArrivalLateness.LateMinutes(
            new TimeOnly(8, 50), new TimeOnly(9, 0), 10, 480));
        Assert.Equal(0, PayrollArrivalLateness.LateMinutes(
            new TimeOnly(9, 10), new TimeOnly(9, 0), 10, 480));
        // لا يتجاوز دقائق الوردية المجدولة.
        Assert.Equal(480, PayrollArrivalLateness.LateMinutes(
            new TimeOnly(20, 0), new TimeOnly(9, 0), 0, 480));
    }

    [Fact]
    public void Rest_day_allowance_excludes_first_missing_days()
    {
        var settings = Settings();
        var rule = new PayrollManualItems.MissingAbsenceRule(true, false, true, true);
        var from = new DateOnly(2026, 12, 7);   // اثنين
        var to = new DateOnly(2026, 12, 11);    // جمعة (عطلة مستثناة)
        // أيام عمل مفقودة: 7،8،9،10 = 4 أيام × 8 = 32 ساعة بلا عدّاد.
        var without = PayrollManualItems.ComputeMissingAbsenceHours(from, to, null, null,
            Array.Empty<PayrollAttendanceDaily>(), new HashSet<DateOnly>(), settings,
            false, rule);
        Assert.Equal(32m, without);

        settings.RestDayAllowance = 2;
        var withAllowance = PayrollManualItems.ComputeMissingAbsenceHours(from, to, null, null,
            Array.Empty<PayrollAttendanceDaily>(), new HashSet<DateOnly>(), settings,
            false, rule);
        Assert.Equal(16m, withAllowance);
    }

    [Fact]
    public void Paid_leave_clears_daily_absence_only_when_enabled()
    {
        var date = new DateOnly(2026, 12, 14);
        var attendance = new[] { Day(worked: 0m, absence: 8m, date: date) };
        var paidDates = new HashSet<DateOnly> { date };

        var cleared = PayrollAttendancePhase1Rules.ClearPaidLeaveAbsence(
            attendance, paidDates, enabled: true);
        Assert.Equal(0m, cleared[0].AbsenceHours);
        // الأصل لا يُمسّ (نسخة حساب فقط).
        Assert.Equal(8m, attendance[0].AbsenceHours);

        var untouched = PayrollAttendancePhase1Rules.ClearPaidLeaveAbsence(
            attendance, paidDates, enabled: false);
        Assert.Equal(8m, untouched[0].AbsenceHours);
    }

    [Fact]
    public void No_attendance_detection_ignores_approved_leave()
    {
        Assert.True(PayrollAttendancePhase1Rules.HasNoAttendance(
            Array.Empty<PayrollAttendanceDaily>(), hasApprovedLeave: false));
        Assert.False(PayrollAttendancePhase1Rules.HasNoAttendance(
            Array.Empty<PayrollAttendanceDaily>(), hasApprovedLeave: true));
        Assert.False(PayrollAttendancePhase1Rules.HasNoAttendance(
            new[] { Day(worked: 8m) }, hasApprovedLeave: false));
        var punchOnly = Day(worked: 0m);
        punchOnly.CheckIn = new TimeOnly(9, 0);
        Assert.False(PayrollAttendancePhase1Rules.HasNoAttendance(
            new[] { punchOnly }, hasApprovedLeave: false));
        Assert.Equal(1, PayrollAttendancePhase1Rules.IncompletePunchDays(new[] { punchOnly }));
    }

    [Fact]
    public void Period_defaults_resolve_24_to_23_and_clamp_short_months()
    {
        var defaults = new PayrollPeriodDefaults { IsEnabled = true, StartDay = 24, EndDay = 23 };
        // 14 ديسمبر داخل فترة 24 نوفمبر – 23 ديسمبر.
        Assert.Equal((new DateOnly(2026, 11, 24), new DateOnly(2026, 12, 23)),
            defaults.Resolve(new DateOnly(2026, 12, 14)));
        // 24 ديسمبر بداية الفترة التالية.
        Assert.Equal((new DateOnly(2026, 12, 24), new DateOnly(2027, 1, 23)),
            defaults.Resolve(new DateOnly(2026, 12, 24)));

        var month = new PayrollPeriodDefaults { IsEnabled = true, StartDay = 1, EndDay = 31 };
        Assert.Equal((new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28)),
            month.Resolve(new DateOnly(2026, 2, 10)));
    }
}
