using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0297 — متغير HOURLY_RATE: سعر الساعة الفعلي الذي يسعّر به المحرك الغياب
/// والتأخير والإضافي (الصريح في ملف الموظف أو المشتق من الوردية)، متاحاً لأي
/// معادلة. متاح فقط — لا يغيّر أي بند أو معادلة قائمة لا تستخدمه.
/// </summary>
public sealed class PayrollHourlyRateVariableTests
{
    private static PayrollAttendanceSettings Settings() => new()
    {
        HoursPerDay = 8m,
        AbsenceBasis = PayrollAttendanceBases.Gross
    };

    private static PayrollCalculationInputs Build(decimal gross, int periodDays,
        decimal? explicitRate = null) =>
        PayrollInputsBuilder.BuildInputs(gross, null, periodDays, Settings(),
            Array.Empty<PayrollItem>(), Array.Empty<PayrollAttendanceDaily>(),
            Array.Empty<PayrollAdjustment>(), Array.Empty<DueAdvanceInstallmentRow>(),
            Array.Empty<DuePenaltyRow>(), missingAbsenceHours: 0m,
            explicitHourlyRate: explicitRate);

    [Fact]
    public void Hourly_rate_is_the_same_derived_rate_the_engine_prices_with()
    {
        // 7200 ÷ 30 يوم ÷ 8 ساعات = 30 للساعة — نفس الرقم الذي يسعّر الغياب والإضافي.
        Assert.Equal(30m, Build(7200m, 30).Values["HOURLY_RATE"]);
    }

    [Fact]
    public void An_explicit_employee_rate_still_wins()
    {
        Assert.Equal(45m, Build(7200m, 30, explicitRate: 45m).Values["HOURLY_RATE"]);
    }

    [Fact]
    public void The_variable_is_known_to_formulas()
    {
        Assert.Contains("HOURLY_RATE", PayrollFormulaService.BaseVariables);
    }

    [Fact]
    public void A_formula_multiplying_hours_by_the_rate_validates()
    {
        var service = new PayrollFormulaService();
        var result = service.Validate(new[]
        {
            new PayrollFormula { Code = "HOURS_PAY_F", Expression = "WORKED_HOURS * HOURLY_RATE" }
        }, PayrollFormulaService.BaseVariables);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }
}
