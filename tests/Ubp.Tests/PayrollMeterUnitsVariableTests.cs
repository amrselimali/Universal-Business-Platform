using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0298 — متغير METER_UNITS_TOTAL: إجمالي وحدات العدّاد المنفذة للموظف في نافذة
/// المتغيرات، أساساً لعمولة البلصات. يُقرأ من سطور التنفيذ بنفس شروط العمولات
/// (مرحَّل، غير معكوس، منسوب للموظف، داخل النافذة) — متاح للمعادلات فقط.
/// </summary>
public sealed class PayrollMeterUnitsVariableTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray()));

    [Fact]
    public void The_variable_is_injected_into_the_item_inputs()
    {
        var built = PayrollInputsBuilder.BuildInputs(7200m, null, 30,
            new PayrollAttendanceSettings { HoursPerDay = 8m },
            Array.Empty<PayrollItem>(), Array.Empty<PayrollAttendanceDaily>(),
            Array.Empty<PayrollAdjustment>(), Array.Empty<DueAdvanceInstallmentRow>(),
            Array.Empty<DuePenaltyRow>(), missingAbsenceHours: 0m,
            explicitHourlyRate: null, latenessDeductionEnabled: true, meterUnitsTotal: 41471m);

        Assert.Equal(41471m, built.Values["METER_UNITS_TOTAL"]);
    }

    [Fact]
    public void The_variable_defaults_to_zero_so_nothing_changes_without_it()
    {
        var built = PayrollInputsBuilder.BuildInputs(7200m, null, 30,
            new PayrollAttendanceSettings { HoursPerDay = 8m },
            Array.Empty<PayrollItem>(), Array.Empty<PayrollAttendanceDaily>(),
            Array.Empty<PayrollAdjustment>(), Array.Empty<DueAdvanceInstallmentRow>(),
            Array.Empty<DuePenaltyRow>());

        Assert.Equal(0m, built.Values["METER_UNITS_TOTAL"]);
    }

    [Fact]
    public void The_variable_is_known_to_formulas()
    {
        Assert.Contains("METER_UNITS_TOTAL", PayrollFormulaService.BaseVariables);

        var result = new PayrollFormulaService().Validate(new[]
        {
            new PayrollFormula { Code = "PULSE_F", Expression = "METER_UNITS_TOTAL * 0.03" }
        }, PayrollFormulaService.BaseVariables);
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Fact]
    public void The_query_uses_the_commission_conditions()
    {
        var sql = Read("src", "Ubp.Infrastructure", "Repositories",
            "PayrollOperationsRepository.MeterUnits.cs");

        Assert.Contains("SUM(el.meter_units)", sql);
        Assert.Contains("be.status = 'posted'", sql);
        Assert.Contains("NOT be.is_reversed", sql);
        Assert.Contains("el.employee_id = @employeeId", sql);
        Assert.Contains("be.execution_date BETWEEN @from AND @to", sql);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
