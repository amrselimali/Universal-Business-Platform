using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0295 — فصل خصم التأخير عن خصم الغياب: عمود late_hours على اليومية، وبند
/// LATE_DEDUCTION بمتغيرَي LATE_HOURS وLATE_DEDUCTION. الشرط الحاكم: مجموع
/// الخصمين = الرقم المدمج القديم بالحرف (فصل وتصنيف، لا إعادة تسعير).
/// </summary>
public sealed class PayrollLateAbsenceSplitTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static PayrollAttendanceSettings Settings(bool absence = true) =>
        new()
        {
            HoursPerDay = 8m,
            AbsenceBasis = PayrollAttendanceBases.Gross,
            AbsenceDeductionEnabled = absence
        };

    private static PayrollCalculationInputs Build(decimal gross, int periodDays,
        PayrollAttendanceSettings settings, params PayrollAttendanceDaily[] days) =>
        Build(gross, periodDays, settings, true, days);

    private static PayrollCalculationInputs Build(decimal gross, int periodDays,
        PayrollAttendanceSettings settings, bool latenessEnabled,
        params PayrollAttendanceDaily[] days) =>
        PayrollInputsBuilder.BuildInputs(gross, null, periodDays, settings,
            Array.Empty<PayrollItem>(), days, Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>(),
            missingAbsenceHours: 0m, explicitHourlyRate: null,
            latenessDeductionEnabled: latenessEnabled);

    private static PayrollAttendanceDaily Day(decimal absenceHours, decimal lateHours) =>
        new() { AbsenceHours = absenceHours, LateHours = lateHours };

    [Fact]
    public void Absence_and_late_deductions_add_up_to_the_previous_merged_amount()
    {
        // 7200 ÷ 30 يوم ÷ 8 ساعات = 30 للساعة، والمدمج القديم 5 ساعات = 150.
        var built = Build(7200m, 30, Settings(), Day(2m, 3m));

        Assert.Equal(60m, built.Values["ABSENCE_DEDUCTION"]);
        Assert.Equal(90m, built.Values["LATE_DEDUCTION"]);
        Assert.Equal(150m, built.Values["ABSENCE_DEDUCTION"] + built.Values["LATE_DEDUCTION"]);
        Assert.Equal(5m, built.Values["LATE_HOURS"] + built.Values["ABSENCE_HOURS"]);
    }

    [Fact]
    public void Without_late_hours_the_absence_deduction_is_exactly_as_before()
    {
        var built = Build(7200m, 30, Settings(), Day(5m, 0m));

        Assert.Equal(150m, built.Values["ABSENCE_DEDUCTION"]);
        Assert.Equal(0m, built.Values["LATE_DEDUCTION"]);
        Assert.Equal(0m, built.Values["LATE_HOURS"]);
    }

    [Fact]
    public void Lateness_switch_prices_the_late_item_and_leaves_absence_alone()
    {
        var built = Build(7200m, 30, Settings(), latenessEnabled: false, Day(2m, 3m));

        Assert.Equal(0m, built.Values["LATE_DEDUCTION"]);
        Assert.Equal(150m, built.Values["ABSENCE_DEDUCTION"]);
    }

    [Fact]
    public void The_single_cap_applies_to_the_combined_amount_not_each_part()
    {
        var built = PayrollInputsBuilder.BuildInputs(100m, null, 30, Settings(),
            Array.Empty<PayrollItem>(), new[] { Day(8m, 2m) }, Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>(),
            missingAbsenceHours: 0m, explicitHourlyRate: 30m,
            latenessDeductionEnabled: true);

        Assert.Equal(100m, built.Values["ABSENCE_DEDUCTION"] + built.Values["LATE_DEDUCTION"]);
        Assert.Equal(80m, built.Values["ABSENCE_DEDUCTION"]);
        Assert.Equal(20m, built.Values["LATE_DEDUCTION"]);
    }

    [Fact]
    public void Lateness_switch_comes_from_the_shift_and_the_late_item_policy_wins()
    {
        // بلا بند تأخير أو بلا سياسة: مفتاح الوردية كما هو.
        Assert.True(PayrollManualItems.ResolveLatenessEnabled(true,
            Array.Empty<PayrollItem>(), Array.Empty<PayrollItemPolicy>(), new DateOnly(2026, 12, 1)));
        Assert.False(PayrollManualItems.ResolveLatenessEnabled(false,
            Array.Empty<PayrollItem>(), Array.Empty<PayrollItemPolicy>(), new DateOnly(2026, 12, 1)));

        // سياسة بند خصم التأخير تغلب مفتاح الوردية.
        var item = new PayrollItem { Id = Guid.NewGuid(), Code = "LATE_DEDUCTION" };
        var policy = new PayrollItemPolicy
        {
            Id = Guid.NewGuid(), PayrollItemId = item.Id, Method = PayrollItemPolicyMethods.Absence,
            Parameters = "{\"absence_enabled\":false}", EffectiveFrom = new DateOnly(2026, 1, 1),
            IsActive = true
        };
        Assert.False(PayrollManualItems.ResolveLatenessEnabled(true, new[] { item },
            new[] { policy }, new DateOnly(2026, 12, 1)));
    }

    [Fact]
    public void The_attendance_rule_still_carries_no_shift_switches()
    {
        // 0275: المفاتيح على الوردية — ومفتاح التأخير لا يعود إلى قاعدة الأسعار.
        Assert.Null(typeof(PayrollAttendanceSettings).GetProperty("LatenessDeductionEnabled"));
    }

    [Fact]
    public void Late_deduction_is_a_system_item_with_its_own_variable()
    {
        Assert.Contains(PayrollSystemItemCodes.LateDeduction, PayrollSystemItemCodes.All);
        Assert.Equal("LATE_DEDUCTION", PayrollInputsBuilder.LateDeductionItemCode);
    }

    [Fact]
    public void Shift_evaluation_splits_late_hours_instead_of_zeroing_absence()
    {
        var code = File.ReadAllText(Path.Combine(RepoRoot, "src", "Ubp.Application",
            "Services", "PayrollShiftService.cs"));

        Assert.Contains("Math.Max(0m, mergedHours - lateHours)", code);
        Assert.Contains("LateHours = lateHours", code);
        Assert.DoesNotContain("if (!shift.LatenessDeductionEnabled) absenceHours = 0m;", code);
    }

    [Fact]
    public void Attendance_screen_shows_the_late_hours_column_from_the_new_field()
    {
        var markup = File.ReadAllText(Path.Combine(RepoRoot, "src", "Ubp.Web",
            "Pages", "Payroll", "Attendance.razor"));

        Assert.Contains("ساعات التأخير", markup);
        Assert.Contains("@context.LateHours.ToString(\"N2\")", markup);
    }

    [Fact]
    public void Amount_detail_has_a_separate_lateness_line()
    {
        var late = File.ReadAllText(Path.Combine(RepoRoot, "src", "Ubp.Application",
            "Services", "PayrollAmountDetailService.Attendance.Lateness.cs"));
        var absence = File.ReadAllText(Path.Combine(RepoRoot, "src", "Ubp.Application",
            "Services", "PayrollAmountDetailService.Attendance.cs"));

        Assert.Contains("Day lateness", late);
        Assert.Contains("تأخير اليوم", late);
        Assert.Contains("Day absence", absence);
        Assert.DoesNotContain("Day absence/lateness", absence);
    }

    [Fact]
    public void The_split_ships_as_a_new_migration_under_the_line_cap()
    {
        var path = Path.Combine(RepoRoot, "src", "Ubp.Infrastructure", "Migrations",
            "Scripts", "0295_payroll_late_absence_split.sql");

        Assert.True(File.Exists(path));
        var script = File.ReadAllLines(path);
        Assert.True(script.Length <= 300, $"migration is {script.Length} lines");
        var text = string.Join("\n", script);
        Assert.Contains("ADD COLUMN IF NOT EXISTS late_hours", text);
        Assert.Contains("LATE_DEDUCTION_F", text);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
