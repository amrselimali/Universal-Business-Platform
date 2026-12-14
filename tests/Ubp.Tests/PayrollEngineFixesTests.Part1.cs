using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من PayrollEngineFixesTests (تقسيم لسقف 300 سطر).</summary>
public sealed partial class PayrollEngineFixesTests
{
    [Fact]
    public void ManualOvertimeValueWinsOverComputed()
    {
        var overtimeItem = Item("OVERTIME", "earning");
        var adjustments = new[]
        {
            new PayrollAdjustment
            {
                Id = Guid.NewGuid(), EmployeeId = Guid.NewGuid(), PayrollItemId = overtimeItem.Id,
                Amount = 3000m, EffectiveDate = new DateOnly(2026, 1, 10),
                Status = PayrollAdjustmentStatuses.Approved
            }
        };
        var built = PayrollInputsBuilder.BuildInputs(30000m, 30000m, 30,
            PayrollAttendanceSettings.Defaults(), new[] { overtimeItem },
            new[] { Day(new DateOnly(2026, 1, 5), 8m, 10m, 0m) },
            adjustments, Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());

        Assert.Equal(3000m, built.Values["OVERTIME_AMOUNT"]);

        var computed = PayrollInputsBuilder.BuildInputs(30000m, 30000m, 30,
            PayrollAttendanceSettings.Defaults(), new[] { overtimeItem },
            new[] { Day(new DateOnly(2026, 1, 5), 8m, 10m, 0m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        Assert.Equal(1250m, computed.Values["OVERTIME_AMOUNT"]);
    }

    [Fact]
    public void InsurableBasisIsUsedWhenConfiguredAndFallsBackToGross()
    {
        var settings = new PayrollAttendanceSettings { AbsenceBasis = PayrollAttendanceBases.Insurable };
        var built = PayrollInputsBuilder.BuildInputs(30000m, 15000m, 30, settings,
            Array.Empty<PayrollItem>(),
            new[] { Day(new DateOnly(2026, 1, 5), 0m, 0m, 16m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        // أساس تأميني 15000: اليومي 500، الساعي 62.5، الغياب 16 × 62.5 = 1000.
        Assert.Equal(1000m, built.Values["ABSENCE_DEDUCTION"]);

        var noInsurable = PayrollInputsBuilder.BuildInputs(30000m, null, 30, settings,
            Array.Empty<PayrollItem>(),
            new[] { Day(new DateOnly(2026, 1, 5), 0m, 0m, 16m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        Assert.Equal(2000m, noInsurable.Values["ABSENCE_DEDUCTION"]);
    }

    [Fact]
    public void ResolverPrefersGroupPolicyOverCompanyPolicy()
    {
        var companyId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var policies = new[]
        {
            new PayrollPolicy
            {
                Id = Guid.NewGuid(), Code = "BONUS_RATE", ScopeType = "payroll_group", ScopeId = groupId,
                EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = true, ValueExpression = "0.05"
            },
            new PayrollPolicy
            {
                Id = Guid.NewGuid(), Code = "BONUS_RATE", ScopeType = "company", ScopeId = companyId,
                EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = true, ValueExpression = "0.02"
            },
            new PayrollPolicy
            {
                Id = Guid.NewGuid(), Code = "BONUS_RATE", ScopeType = "company", ScopeId = companyId,
                EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = false, ValueExpression = "0.99"
            }
        };
        var resolver = new PayrollPolicyResolver();
        var date = new DateOnly(2026, 1, 31);

        var inGroup = resolver.Resolve("BONUS_RATE", date,
            new PayrollPolicyResolutionContext
            {
                CompanyId = companyId, PayrollGroupId = groupId, EmployeeId = Guid.NewGuid()
            }, policies);
        Assert.Equal("0.05", inGroup!.ValueExpression);

        var outGroup = resolver.Resolve("BONUS_RATE", date,
            new PayrollPolicyResolutionContext
            {
                CompanyId = companyId, PayrollGroupId = null, EmployeeId = Guid.NewGuid()
            }, policies);
        Assert.Equal("0.02", outGroup!.ValueExpression);
    }

    [Fact]
    public void PolicyInputsExposeResolvedValuesAndIgnoreUnevaluatableOnes()
    {
        var companyId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var policies = new[]
        {
            new PayrollPolicy
            {
                Id = Guid.NewGuid(), Code = "BONUS_RATE", ScopeType = "payroll_group", ScopeId = groupId,
                EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = true, ValueExpression = "BASE * 0.1"
            },
            new PayrollPolicy
            {
                Id = Guid.NewGuid(), Code = "BROKEN", ScopeType = "company", ScopeId = companyId,
                EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = true, ValueExpression = "UNKNOWN_VAR + 1"
            }
        };
        var inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m };
        var resolved = PayrollPolicyInputs.Resolve(new PayrollPolicyResolver(), policies,
            new PayrollPolicyResolutionContext
            {
                CompanyId = companyId, PayrollGroupId = groupId, EmployeeId = Guid.NewGuid()
            },
            new DateOnly(2026, 1, 31), inputs);

        Assert.Equal(1000m, resolved["POLICY_BONUS_RATE"]);
        Assert.DoesNotContain("POLICY_BROKEN", resolved.Keys);

        var none = PayrollPolicyInputs.Resolve(new PayrollPolicyResolver(),
            Array.Empty<PayrollPolicy>(),
            new PayrollPolicyResolutionContext { EmployeeId = Guid.NewGuid() },
            new DateOnly(2026, 1, 31), inputs);
        Assert.Empty(none);
    }

    [Fact]
    public void ProrationUsesCalendarPeriodDays()
    {
        var result = PayrollProration.Calculate(
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), new DateOnly(2026, 1, 16), null);

        Assert.Equal(16, result.ApplicableDays);
        Assert.Equal(31, result.PeriodDays);
        Assert.Equal(decimal.Round(16m / 31m, 6), result.Factor);
    }
}
