using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// هارنس بنود محرك المرتبات (أ، ج، 1، 5 — ميجريشن 0253): ترتيب المعادلات،
/// التنسيب الموحد، AffectsNetSalary، IsTaxable، خصم الغياب/الإضافي، Resolver، وسجل تخطي المنتهية خدمتهم.
/// </summary>
public sealed partial class PayrollEngineFixesTests
{
    private static PayrollTaxPolicy FlatTax(decimal rate) => new()
    {
        Id = Guid.NewGuid(), Code = "TEST", EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = true,
        Brackets = new[] { new PayrollTaxBracket { UpperLimit = 1000000m, Rate = rate, BracketOrder = 1 } }
    };

    private static PayrollEmployeeCalculator Calculator() => new(
        new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(), new PayrollFormulaService()),
        new PayrollCalculationEngines(), new PayrollExpressionEvaluator());

    private static PayrollCalculationOrchestrator Orchestrator() => new(
        new PayrollExpressionEvaluator(), new PayrollFormulaService());

    private static PayrollItem Item(string code, string category, bool affectsNet = true,
        bool taxable = false, bool insurable = false) => new()
    {
        Id = Guid.NewGuid(), Code = code, NameAr = code, CategoryCode = category,
        AffectsNetSalary = affectsNet, IsTaxable = taxable, IsInsurable = insurable
    };

    private static PayrollItemVersion FormulaVersion(Guid itemId, string formulaCode) => new()
    {
        PayrollItemId = itemId, EffectiveFrom = new DateOnly(2020, 1, 1),
        CalculationType = "formula", FormulaCode = formulaCode
    };

    [Fact]
    public void FormulaDependingOnLaterItemComputesCorrectly()
    {
        var aaa = Item("AAA", "earning");
        var zzz = Item("ZZZ", "earning");
        var result = Orchestrator().Calculate(new PayrollCalculationRequest
        {
            EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 31),
            Items = new[] { aaa, zzz },
            Versions = new[] { FormulaVersion(aaa.Id, "F_AAA"), FormulaVersion(zzz.Id, "F_ZZZ") },
            Formulas = new[]
            {
                new PayrollFormula { Code = "F_AAA", Expression = "ZZZ + 100" },
                new PayrollFormula { Code = "F_ZZZ", Expression = "BASE * 0.1" }
            },
            Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m }
        });

        Assert.Equal(1000m, result.Lines.First(x => x.ItemCode == "ZZZ").Amount);
        Assert.Equal(1100m, result.Lines.First(x => x.ItemCode == "AAA").Amount);
        // السطور تبقى بترتيب البنود الأصلي (بالكود) — ترتيب التقييم لا يغيّر العرض.
        Assert.Equal("AAA", result.Lines[0].ItemCode);
        Assert.Equal("ZZZ", result.Lines[1].ItemCode);
    }

    [Fact]
    public void FormulaReferencingAnotherFormulaCodeResolvesInTopologicalOrder()
    {
        var p = Item("P", "earning");
        var q = Item("Q", "earning");
        var result = Orchestrator().Calculate(new PayrollCalculationRequest
        {
            EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 31),
            Items = new[] { p, q },
            Versions = new[] { FormulaVersion(p.Id, "F_P"), FormulaVersion(q.Id, "F_Q") },
            Formulas = new[]
            {
                new PayrollFormula { Code = "F_P", Expression = "F_Q + 5" },
                new PayrollFormula { Code = "F_Q", Expression = "BASE * 0.1" }
            },
            Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m }
        });

        Assert.Equal(1000m, result.Lines.First(x => x.ItemCode == "Q").Amount);
        Assert.Equal(1005m, result.Lines.First(x => x.ItemCode == "P").Amount);
    }

    [Fact]
    public void CircularFormulaDependencyIsRejectedByValidate()
    {
        var validation = new PayrollFormulaService().Validate(new[]
        {
            new PayrollFormula { Code = "F1", Expression = "F2 + 1" },
            new PayrollFormula { Code = "F2", Expression = "F1 + 1" }
        });

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, e => e.Contains("Circular", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CircularItemDependencyIsRejectedByOrchestrator()
    {
        var a = Item("A", "earning");
        var b = Item("B", "earning");
        var error = Assert.Throws<InvalidOperationException>(() => Orchestrator().Calculate(
            new PayrollCalculationRequest
            {
                EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 31),
                Items = new[] { a, b },
                Versions = new[] { FormulaVersion(a.Id, "F_A"), FormulaVersion(b.Id, "F_B") },
                Formulas = new[]
                {
                    new PayrollFormula { Code = "F_A", Expression = "B + 1" },
                    new PayrollFormula { Code = "F_B", Expression = "A + 1" }
                },
                Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m }
            }));

        Assert.Contains("Circular payroll item dependency", error.Message);
    }

    [Fact]
    public void AffectsNetSalaryFalseItemDoesNotChangeNetButKeepsLineAndCost()
    {
        var basic = Item("BASIC", "earning", taxable: true);
        var memo = Item("MEMO", "earning", affectsNet: false, taxable: true);
        PayrollCalculationBreakdown WithMemo(bool includeMemo)
        {
            var items = includeMemo ? new[] { basic, memo } : new[] { basic };
            var versions = includeMemo
                ? new[] { FormulaVersion(basic.Id, "F_BASIC"), FormulaVersion(memo.Id, "F_MEMO") }
                : new[] { FormulaVersion(basic.Id, "F_BASIC") };
            var formulas = includeMemo
                ? new[]
                {
                    new PayrollFormula { Code = "F_BASIC", Expression = "BASE" },
                    new PayrollFormula { Code = "F_MEMO", Expression = "BASE * 0.5" }
                }
                : new[] { new PayrollFormula { Code = "F_BASIC", Expression = "BASE" } };
            return Calculator().Calculate(new PayrollEmployeeCalculationInput
            {
                EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 1),
                PeriodFrom = new DateOnly(2026, 1, 1), PeriodTo = new DateOnly(2026, 1, 31),
                ContractGross = 10000m, ContractInsurable = 10000m,
                Items = items, Versions = versions, Formulas = formulas,
                Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m },
                TaxPolicy = FlatTax(0.10m)
            });
        }

        var withMemo = WithMemo(true);
        var withoutMemo = WithMemo(false);

        Assert.Equal(10000m, withMemo.GrossAmount);
        Assert.Equal(10000m, withMemo.TaxableIncome);
        Assert.Equal(1000m, withMemo.TaxCurrent);
        Assert.Equal(withoutMemo.NetAmount, withMemo.NetAmount);
        Assert.Equal(9000m, withMemo.NetAmount);
        var memoLine = Assert.Single(withMemo.Lines, x => x.Code == "MEMO");
        Assert.Equal(5000m, memoLine.Amount);
        Assert.Equal(5000m, memoLine.CostAmount);
    }

    [Fact]
    public void TaxableDeductionDoesNotIncreaseTaxableBase()
    {
        var basic = Item("BASIC", "earning", taxable: true);
        var fine = Item("FINE", "deduction", taxable: true);
        var breakdown = Calculator().Calculate(new PayrollEmployeeCalculationInput
        {
            EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 1),
            PeriodFrom = new DateOnly(2026, 1, 1), PeriodTo = new DateOnly(2026, 1, 31),
            ContractGross = 10000m, ContractInsurable = 10000m,
            Items = new[] { basic, fine },
            Versions = new[] { FormulaVersion(basic.Id, "F_BASIC"), FormulaVersion(fine.Id, "F_FINE") },
            Formulas = new[]
            {
                new PayrollFormula { Code = "F_BASIC", Expression = "BASE" },
                new PayrollFormula { Code = "F_FINE", Expression = "1000" }
            },
            Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m },
            TaxPolicy = FlatTax(0.10m)
        });

        Assert.Equal(10000m, breakdown.TaxableIncome);
        Assert.Equal(1000m, breakdown.TaxCurrent);
        Assert.Equal(2000m, breakdown.DeductionsAmount);
        Assert.Equal(8000m, breakdown.NetAmount);
    }

    [Fact]
    public void NonTaxableAdjustmentIsExcludedFromItsItemTaxBase()
    {
        var basic = Item("BASIC", "earning", taxable: true);
        var bonus = Item("BONUS", "earning", taxable: true);
        PayrollCalculationBreakdown Run(IReadOnlyDictionary<string, decimal> nonTaxable) =>
            Calculator().Calculate(new PayrollEmployeeCalculationInput
            {
                EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 1),
                PeriodFrom = new DateOnly(2026, 1, 1), PeriodTo = new DateOnly(2026, 1, 31),
                ContractGross = 10000m, ContractInsurable = 10000m,
                Items = new[] { basic, bonus },
                Versions = new[] { FormulaVersion(basic.Id, "F_BASIC"), FormulaVersion(bonus.Id, "F_BONUS") },
                Formulas = new[]
                {
                    new PayrollFormula { Code = "F_BASIC", Expression = "BASE" },
                    new PayrollFormula { Code = "F_BONUS", Expression = "BONUS" }
                },
                Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m, ["BONUS"] = 500m },
                NonTaxableAdjustments = nonTaxable,
                TaxPolicy = FlatTax(0.10m)
            });

        var excluded = Run(new Dictionary<string, decimal> { ["BONUS"] = 300m });
        Assert.Equal(10200m, excluded.TaxableIncome);
        Assert.Equal(1020m, excluded.TaxCurrent);
        Assert.Equal(500m, excluded.Lines.First(x => x.Code == "BONUS").Amount);

        var included = Run(new Dictionary<string, decimal>());
        Assert.Equal(10500m, included.TaxableIncome);
        Assert.Equal(1050m, included.TaxCurrent);
    }

    private static PayrollAttendanceDaily Day(DateOnly date, decimal worked, decimal overtime, decimal absence) => new()
    {
        Id = Guid.NewGuid(), EmployeeId = Guid.NewGuid(), WorkDate = date,
        WorkedHours = worked, OvertimeHours = overtime, AbsenceHours = absence
    };

    [Fact]
    public void BuildInputsUsesProratedGrossAndDocumentedAbsenceRule()
    {
        var built = PayrollInputsBuilder.BuildInputs(30000m, 30000m, 30,
            PayrollAttendanceSettings.Defaults(), Array.Empty<PayrollItem>(),
            new[] { Day(new DateOnly(2026, 1, 5), 8m, 10m, 16m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());

        Assert.Equal(30000m, built.Values["BASE"]);
        Assert.Equal(30000m, built.Values["GROSS"]);
        Assert.Equal(30000m, built.Values["CONTRACT_GROSS"]);
        // الأجر اليومي 30000 ÷ 30 = 1000؛ الساعي 1000 ÷ 8 = 125؛ الغياب 16 × 125 = 2000.
        Assert.Equal(2000m, built.Values["ABSENCE_DEDUCTION"]);
        // الإضافي 10 × 125 × 1 = 1250.
        Assert.Equal(1250m, built.Values["OVERTIME_AMOUNT"]);
    }

    [Fact]
    public void AbsenceDeductionIsCappedAtProratedGrossAndDisabledIsZero()
    {
        var capped = PayrollInputsBuilder.BuildInputs(30000m, 30000m, 30,
            PayrollAttendanceSettings.Defaults(), Array.Empty<PayrollItem>(),
            new[] { Day(new DateOnly(2026, 1, 5), 0m, 0m, 400m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        // 400 × 125 = 50000 تُقفل عند 30000.
        Assert.Equal(30000m, capped.Values["ABSENCE_DEDUCTION"]);

        var disabled = PayrollInputsBuilder.BuildInputs(30000m, 30000m, 30,
            new PayrollAttendanceSettings { AbsenceDeductionEnabled = false },
            Array.Empty<PayrollItem>(),
            new[] { Day(new DateOnly(2026, 1, 5), 8m, 10m, 16m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        Assert.Equal(0m, disabled.Values["ABSENCE_DEDUCTION"]);
        Assert.Equal(1250m, disabled.Values["OVERTIME_AMOUNT"]);
    }

}

/// <summary>تحقق على ubp_test نظيفة (TestDb يعيد بناء المخطط ويشغّل كل الميجريشنات بما فيها 0253).</summary>
