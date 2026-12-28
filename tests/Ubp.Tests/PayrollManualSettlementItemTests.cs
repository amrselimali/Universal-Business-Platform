using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// التسوية اليدوية المعتمدة تؤثر في البند المحمّلة عليه أياً كان نوع حسابه:
/// تُجمع فوق نتيجة المعادلة/النسبة، واليدوي فيه التسوية بمدخله أصلاً،
/// وبلا ازدواج إن قرأتها المعادلة من مدخلها (إشارة ذاتية)، وتسوية
/// الإضافي تُجمع فوق المحسوب من الحضور كسائر بنود المعادلة.
/// حالة صاحب المشروع: ساعات عمل 17.68 × 30 = 530.40 وتسوية ‎-45 فالبند 485.40.
/// </summary>
public sealed class PayrollManualSettlementItemTests
{
    private static PayrollCalculationOrchestrator Orchestrator() => new(
        new PayrollExpressionEvaluator(), new PayrollFormulaService());

    private static PayrollItem Item(string code) => new()
    {
        Id = Guid.NewGuid(), Code = code, NameAr = code,
        CategoryCode = "earning", AffectsNetSalary = true, AllowNegative = true
    };

    private static PayrollItemVersion Version(Guid itemId, string type,
        string? formulaCode = null, decimal? percentage = null) => new()
    {
        PayrollItemId = itemId, EffectiveFrom = new DateOnly(2020, 1, 1),
        CalculationType = type, FormulaCode = formulaCode, Percentage = percentage
    };

    private static PayrollCalculatedLine Line(PayrollItem item, PayrollItemVersion version,
        Dictionary<string, decimal> inputs, Dictionary<string, decimal> adjustments,
        params PayrollFormula[] formulas) =>
        Orchestrator().Calculate(new PayrollCalculationRequest
        {
            EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP",
            AsOfDate = new DateOnly(2026, 12, 31),
            Items = new[] { item }, Versions = new[] { version }, Formulas = formulas,
            Inputs = inputs, ItemAdjustments = adjustments
        }).Lines.Single();

    private static decimal Amount(PayrollItem item, PayrollItemVersion version,
        Dictionary<string, decimal> inputs, Dictionary<string, decimal> adjustments,
        params PayrollFormula[] formulas) =>
        Orchestrator().Calculate(new PayrollCalculationRequest
        {
            EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP",
            AsOfDate = new DateOnly(2026, 12, 31),
            Items = new[] { item }, Versions = new[] { version }, Formulas = formulas,
            Inputs = inputs, ItemAdjustments = adjustments
        }).Lines.Single().Amount;

    [Fact]
    public void NegativeSettlementReducesFormulaItem()
    {
        var item = Item("WORKED_HOURS_ITEM");
        var amount = Amount(item, Version(item.Id, "formula", "F_WH"),
            new() { ["WORKED_HOURS"] = 17.68m, ["HOURLY_RATE"] = 30m,
                    ["WORKED_HOURS_ITEM"] = -45m },
            new() { ["WORKED_HOURS_ITEM"] = -45m },
            new PayrollFormula { Code = "F_WH", Expression = "WORKED_HOURS * HOURLY_RATE" });
        Assert.Equal(485.40m, amount);
    }

    [Fact]
    public void PositiveSettlementIncreasesFormulaItem()
    {
        var item = Item("BONUS");
        var amount = Amount(item, Version(item.Id, "formula", "F_BONUS"),
            new() { ["BASE"] = 1000m, ["BONUS"] = 75m },
            new() { ["BONUS"] = 75m },
            new PayrollFormula { Code = "F_BONUS", Expression = "BASE * 0.1" });
        Assert.Equal(175m, amount);
    }

    [Fact]
    public void SettlementAppliesOnPercentageItem()
    {
        var item = Item("ALLOWANCE");
        var amount = Amount(item, Version(item.Id, "percentage", percentage: 10m),
            new() { ["CONTRACT_GROSS"] = 10000m, ["ALLOWANCE"] = -45m },
            new() { ["ALLOWANCE"] = -45m });
        Assert.Equal(955m, amount);
    }

    [Fact]
    public void ManualItemKeepsSettlementOnce()
    {
        var item = Item("FIXED");
        var amount = Amount(item, Version(item.Id, "manual"),
            new() { ["FIXED"] = 500m - 45m },
            new() { ["FIXED"] = -45m });
        Assert.Equal(455m, amount);
    }

    [Fact]
    public void SelfReferencingFormulaDoesNotDoubleSettlement()
    {
        var item = Item("WORKED_HOURS_ITEM");
        var amount = Amount(item, Version(item.Id, "formula", "F_WH"),
            new() { ["WORKED_HOURS"] = 17.68m, ["HOURLY_RATE"] = 30m,
                    ["WORKED_HOURS_ITEM"] = -45m },
            new() { ["WORKED_HOURS_ITEM"] = -45m },
            new PayrollFormula
            {
                Code = "F_WH",
                Expression = "WORKED_HOURS * HOURLY_RATE + WORKED_HOURS_ITEM"
            });
        Assert.Equal(485.40m, amount);
    }

    [Fact]
    public void OvertimeSettlementAddsAboveComputedWithoutDoubling()
    {
        // حالة حبيبة: محسوب حضور 434.25 + تسوية يدوية 200 = 634.25،
        // والتسوية تدخل مرة واحدة رغم وجودها في مدخل البند أيضاً.
        var item = Item("OVERTIME");
        var line = Line(item, Version(item.Id, "formula", "OVERTIME_F"),
            new() { ["OVERTIME_AMOUNT"] = 434.25m, ["OVERTIME"] = 634.25m },
            new() { ["OVERTIME"] = 200m },
            new PayrollFormula { Code = "OVERTIME_F", Expression = "OVERTIME_AMOUNT" });
        Assert.Equal(634.25m, line.Amount);
        Assert.Equal(200m, line.AdjustmentApplied);
    }

    [Fact]
    public void AppliedAmountIsWhatActuallyEnteredTheItem()
    {
        var item = Item("WORKED_HOURS_ITEM");
        var line = Line(item, Version(item.Id, "formula", "F_WH"),
            new() { ["WORKED_HOURS"] = 17.68m, ["HOURLY_RATE"] = 30m,
                    ["WORKED_HOURS_ITEM"] = -45m },
            new() { ["WORKED_HOURS_ITEM"] = -45m },
            new PayrollFormula { Code = "F_WH", Expression = "WORKED_HOURS * HOURLY_RATE" });
        Assert.Equal(485.40m, line.Amount);
        Assert.Equal(-45m, line.AdjustmentApplied);
    }

    [Fact]
    public void RunPayrollSettlementEntersItemInputsAndAdjustments()
    {
        // تسوية عداد 68.27 «ضمن المرتب» على بند جزاءات خلية صفر.
        var item = Item("PENALTIES_X");
        var built = PayrollInputsBuilder.BuildInputs(1000m, null, 31,
            new PayrollAttendanceSettings { HoursPerDay = 8m },
            new[] { item }, Array.Empty<PayrollAttendanceDaily>(),
            Array.Empty<PayrollAdjustment>(), Array.Empty<DueAdvanceInstallmentRow>(),
            Array.Empty<DuePenaltyRow>(),
            runSettlements: new[]
            {
                new RunPayrollSettlementRow(Guid.NewGuid(), item.Id, 68.27m,
                    new DateOnly(2026, 12, 23))
            });
        Assert.Equal(68.27m, built.Values["PENALTIES_X"]);
        Assert.Equal(68.27m, built.ItemAdjustments["PENALTIES_X"]);
    }

    [Fact]
    public void SettlementSwallowedByItemCapAppliedNothing()
    {
        // حد أقصى 1000 وقيمة 1000 وتسوية +200: ابتلعها الحد فلم يدخل منها شيء،
        // فلا تُعلَّم محسوبة وتبقى معتمدة لدورة تقدر تؤثر فيها.
        var item = Item("CAPPED");
        var version = Version(item.Id, "manual");
        version.MaximumValue = 1000m;
        var line = Line(item, version,
            new() { ["CAPPED"] = 1200m }, new() { ["CAPPED"] = 200m });
        Assert.Equal(1000m, line.Amount);
        Assert.Equal(0m, line.AdjustmentApplied);
    }
}
