using Ubp.Application.Services;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// «ساعات يوم العمل» في سياسة البند: الخانة الفاضية تُحفظ غير مضبوطة (null)
/// لا 8، فيبقى الحساب على ساعات وردية الموظف؛ والافتراضي 8 لا يُستعمل إلا لموظف
/// بلا إسناد وردية سارية. (وقع فعلياً: سياسة محفوظة بـ 8 خفّضت المقام لكل الموظفين.)
/// </summary>
public sealed class PayrollPolicyHoursPerDayTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray()));

    [Fact]
    public void Empty_hours_per_day_is_stored_as_unset_not_eight()
    {
        var json = PayrollItemPolicyParams.ToJson(
            new PayrollAttendanceSettings { HoursPerDay = 0m }, includeAbsence: true);
        var parsed = PayrollItemPolicyParams.Parse(json);

        Assert.Null(parsed.HoursPerDay);
        Assert.DoesNotContain("\"hours_per_day\":8", json);
    }

    [Fact]
    public void An_explicit_hours_per_day_is_still_stored()
    {
        var json = PayrollItemPolicyParams.ToJson(
            new PayrollAttendanceSettings { HoursPerDay = 10m }, includeAbsence: false);

        Assert.Equal(10m, PayrollItemPolicyParams.Parse(json).HoursPerDay);
    }

    [Fact]
    public void Unset_policy_hours_per_day_keeps_the_shift_hours()
    {
        var shift = new AttendanceShift { StartTime = "09:00", EndTime = "19:00", BreakMinutes = 0 };
        var fromShift = PayrollShiftPolicies.ResolveSettings(shift);
        Assert.Equal(10m, fromShift.HoursPerDay);

        var item = new PayrollItem { Id = Guid.NewGuid(), Code = "ABSENCE_DEDUCTION" };
        var unset = new PayrollItemPolicy
        {
            Id = Guid.NewGuid(), PayrollItemId = item.Id, Method = PayrollItemPolicyMethods.Absence,
            Parameters = "{\"absence_enabled\":true,\"hours_per_day\":null}",
            EffectiveFrom = new DateOnly(2026, 1, 1), IsActive = true
        };
        var merged = PayrollManualItems.ResolveAttendanceSettings(fromShift, new[] { item },
            new[] { unset }, new DateOnly(2026, 12, 1));
        Assert.Equal(10m, merged.HoursPerDay);

        // قيمة صريحة في السياسة تبقى غالبة كما قبل.
        var explicitEight = new PayrollItemPolicy
        {
            Id = unset.Id, PayrollItemId = item.Id, Method = PayrollItemPolicyMethods.Absence,
            Parameters = "{\"absence_enabled\":true,\"hours_per_day\":8}",
            EffectiveFrom = new DateOnly(2026, 1, 1), IsActive = true
        };
        var overridden = PayrollManualItems.ResolveAttendanceSettings(fromShift, new[] { item },
            new[] { explicitEight }, new DateOnly(2026, 12, 1));
        Assert.Equal(8m, overridden.HoursPerDay);
    }

    [Fact]
    public void Eight_stays_the_fallback_for_an_employee_without_an_active_shift()
    {
        Assert.Equal(8m, PayrollShiftPolicies.ResolveSettings(null).HoursPerDay);
    }

    [Fact]
    public void The_policy_screen_and_service_no_longer_inject_eight()
    {
        var screen = Read("src", "Ubp.Web", "Pages", "Payroll", "ItemPolicies.razor.cs");
        var service = Read("src", "Ubp.Application", "Services", "PayrollItemPolicyService.cs");

        Assert.DoesNotContain("_hoursPerDay ?? 8m", screen);
        Assert.Equal(2, screen.Split("_hoursPerDay ?? 0m").Length - 1);
        Assert.DoesNotContain("HoursPerDay = @params.HoursPerDay ?? 8m", service);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
