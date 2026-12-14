using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إعداد المرتبات الأولي (منطق نقي): حالة الخطوات من الأعداد الفعلية،
/// وقيم الإعداد الجاهز الشائعة على سياسة الوردية وسياسة خصم الغياب دون
/// مساس بالنسب والمعاملات والبارامترات المضبوطة.
/// </summary>
public sealed class PayrollSetupTests
{
    [Fact]
    public void Steps_are_missing_on_empty_data_and_done_on_full_data()
    {
        var empty = PayrollSetupSteps.Build(new PayrollSetupCounts());
        Assert.Equal(7, empty.Count);
        Assert.All(empty, step => Assert.False(step.IsDone));

        var full = PayrollSetupSteps.Build(new PayrollSetupCounts
        {
            ActiveItems = 5, ActivePolicies = 3,
            ActiveEmployees = 4, ApprovedEmployees = 4,
            EmployeesWithActiveItems = 4,
            ActiveShifts = 2, AssignedEmployees = 4,
            ShiftsWithCommonRules = 2, MissingDayEnabled = true,
            CommissionEngineEnabled = true, CommissionItemSet = true,
            ActiveCommissionRules = 6, ActiveCommissionExceptions = 1,
            EnabledChecks = 9, TotalChecks = 9,
            PermissionScreensGranted = 3, PermissionScreensTotal = 3
        });
        Assert.All(full, step => Assert.True(step.IsDone));
    }

    [Fact]
    public void Steps_track_partial_progress_per_step()
    {
        var steps = PayrollSetupSteps.Build(new PayrollSetupCounts
        {
            ActiveItems = 5, ActivePolicies = 0,
            ActiveEmployees = 4, ApprovedEmployees = 3,
            EmployeesWithActiveItems = 4,
            ActiveShifts = 1, AssignedEmployees = 4,
            ShiftsWithCommonRules = 1, MissingDayEnabled = false,
            CommissionEngineEnabled = false, CommissionItemSet = true,
            ActiveCommissionRules = 6,
            EnabledChecks = 2, TotalChecks = 9,
            PermissionScreensGranted = 1, PermissionScreensTotal = 3
        }).ToDictionary(s => s.Code, s => s.IsDone);

        Assert.False(steps[PayrollSetupStepCodes.ItemsPolicies]);
        Assert.False(steps[PayrollSetupStepCodes.Employees]);
        Assert.True(steps[PayrollSetupStepCodes.Shifts]);
        Assert.False(steps[PayrollSetupStepCodes.AttendanceRules]);
        Assert.False(steps[PayrollSetupStepCodes.Commissions]);
        Assert.True(steps[PayrollSetupStepCodes.Validation]);
        Assert.False(steps[PayrollSetupStepCodes.Permissions]);
    }

    [Fact]
    public void Preset_on_shift_sets_common_rules_and_keeps_custom_values()
    {
        var shift = new AttendanceShift
        {
            Code = "S1", NameAr = "وردية", GraceMinutes = 9,
            OvertimeMultiplier = 1.75m, WeekendDays = "Friday",
            LatenessByArrivalEnabled = true,
            OvertimeTier2ThresholdHours = 2m, OvertimeTier2Multiplier = 2.5m,
            RestDayAllowance = 3, IncompleteThresholdTime = "12:00"
        };

        PayrollSetupPreset.ApplyToShift(shift);

        Assert.Equal(PayrollDayDeductionBases.FixedDivisor, shift.DayDeductionBasis);
        Assert.Equal(30m, shift.DayDeductionDivisor);
        Assert.True(shift.IncompletePunchEnabled);
        Assert.True(shift.ApplyRulesInCycle);
        Assert.True(shift.PaidLeaveClearsAbsence);
        Assert.Equal(PayrollNoAttendanceAlertModes.Warning,
            shift.NoAttendanceAlertMode);
        Assert.True(PayrollSetupPreset.HasCommonAttendanceRules(shift));
        // قيم خاصة لا يمسّها الإعداد الجاهز:
        Assert.Equal(9, shift.GraceMinutes);
        Assert.Equal(1.75m, shift.OvertimeMultiplier);
        Assert.Equal("Friday", shift.WeekendDays);
        Assert.True(shift.LatenessByArrivalEnabled);
        Assert.Equal(2m, shift.OvertimeTier2ThresholdHours);
        Assert.Equal(2.5m, shift.OvertimeTier2Multiplier);
        Assert.Equal(3, shift.RestDayAllowance);
        Assert.Equal("12:00", shift.IncompleteThresholdTime);
    }

    [Fact]
    public void Preset_on_absence_policy_sets_four_keys_and_keeps_parameters()
    {
        var policy = new PayrollItemPolicy
        {
            Method = PayrollItemPolicyMethods.Absence,
            Parameters = "{\"hours_per_day\":7.5,\"weekend_days\":\"Friday\"}"
        };

        PayrollSetupPreset.ApplyToAbsencePolicy(policy);

        Assert.True(PayrollSetupPreset.HasMissingDayKeys(policy));
        Assert.Equal("{\"hours_per_day\":7.5,\"weekend_days\":\"Friday\"}",
            policy.Parameters);
    }
}
