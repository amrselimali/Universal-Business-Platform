using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 1 من حزمة استكمال دورة المرتبات — إصلاح الخلل المؤكد (اختبارات نقية):
/// (1) أساس «الراتب التأميني» لبند النسبة = مجموع البنود الثابتة التأمينية لا
/// كامل إجمالي العقد؛ (2) تسوية يدوية مسودة لا تُحسب؛ (4) حد أدنى تأميني لا
/// يرفع وعاءً صفرياً. بقية البنود في PayrollPhase1FixesDbTests.
/// </summary>
public sealed class PayrollPhase1FixesTests
{
    private static PayrollEmployeeCalculator Calculator() => new(
        new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(), new PayrollFormulaService()),
        new PayrollCalculationEngines(), new PayrollExpressionEvaluator());

    private static PayrollItem Item(string code, bool insurable = false) => new()
    {
        Id = Guid.NewGuid(), Code = code, NameAr = code, CategoryCode = "earning",
        IsTaxable = true, IsInsurable = insurable, AffectsNetSalary = true
    };

    private static PayrollItemVersion Manual(PayrollItem item) => new()
    {
        Id = Guid.NewGuid(), PayrollItemId = item.Id, EffectiveFrom = DateOnly.MinValue,
        CalculationType = "manual", RoundingMode = "none", IsApproved = true
    };

    [Fact]
    public void PercentageItemOnInsurableBaseUsesFixedInsurableSumNotContractGross()
    {
        // ثابت تأميني 4000 + ثابت غير تأميني 6000 ⇒ إجمالي العقد 10000؛
        // بند نسبة 10% بأساس الراتب التأميني يجب أن يكون 400 لا 1000.
        var insurableFixed = Item("P1_INS", insurable: true);
        var otherFixed = Item("P1_OTHER");
        var percent = Item("P1_PCT");
        var items = new[] { insurableFixed, otherFixed, percent };
        var employeeItems = new[]
        {
            new PayrollEmployeeItem { PayrollItemId = insurableFixed.Id, IsActive = true, Amount = 4000m },
            new PayrollEmployeeItem { PayrollItemId = otherFixed.Id, IsActive = true, Amount = 6000m },
            new PayrollEmployeeItem { PayrollItemId = percent.Id, IsActive = true, Amount = 0m }
        };
        var policies = new[]
        {
            new PayrollItemPolicy
            {
                PayrollItemId = percent.Id, Method = PayrollItemPolicyMethods.Percentage,
                Parameters = PayrollItemPolicyParams.ToJson(10m, PayrollItemPolicyBases.Insurable),
                EffectiveFrom = new DateOnly(2026, 1, 1), IsActive = true
            }
        };
        var asOf = new DateOnly(2026, 1, 31);
        var basis = PayrollManualItems.ComputeBasis(items, employeeItems, policies, asOf, 1m);
        Assert.Equal(10000m, basis.ContractGross);
        Assert.Equal(4000m, basis.InsurableFixed);

        var versions = basis.ActivatedItems
            .Select(item => PayrollManualItems.ResolveVersion(item, null,
                PayrollManualItems.EffectivePolicy(policies, item.Id, asOf),
                Array.Empty<PayrollFormula>()))
            .ToList();
        var breakdown = Calculator().Calculate(new PayrollEmployeeCalculationInput
        {
            EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP",
            PeriodFrom = new DateOnly(2026, 1, 1), PeriodTo = asOf, AsOfDate = asOf,
            ContractGross = basis.ContractGross, ContractInsurable = null,
            InsurableFixedAmount = basis.InsurableFixed,
            Items = basis.ActivatedItems, Versions = versions,
            Inputs = new Dictionary<string, decimal>(basis.CellInputs)
        });

        var line = Assert.Single(breakdown.Lines, x => x.Code == "P1_PCT");
        Assert.Equal(400m, line.Amount);
        Assert.Equal(10400m, breakdown.GrossAmount);
    }

    [Fact]
    public void DraftAdjustmentIsExcludedFromRunInputsAndAdjustmentEngine()
    {
        var item = Item("P1_ADJ");
        PayrollAdjustment Adj(decimal amount, string status) => new()
        {
            Id = Guid.NewGuid(), EmployeeId = Guid.NewGuid(), PayrollItemId = item.Id,
            Amount = amount, EffectiveDate = new DateOnly(2026, 1, 15),
            IsTaxable = true, IsInsurable = true, Status = status
        };
        var adjustments = new[]
        {
            Adj(1000m, PayrollAdjustmentStatuses.Draft),
            Adj(500m, PayrollAdjustmentStatuses.Approved),
            Adj(-200m, PayrollAdjustmentStatuses.Draft)
        };

        var built = PayrollInputsBuilder.BuildInputs(10000m, 10000m, 31,
            PayrollAttendanceSettings.Defaults(), new[] { item },
            Array.Empty<PayrollAttendanceDaily>(), adjustments,
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        Assert.Equal(500m, built.Values["ADJUSTMENTS"]);
        Assert.Equal(0m, built.Values["DEDUCTIONS"]);
        Assert.Equal(500m, built.Values["P1_ADJ"]);

        var result = PayrollAdjustmentEngine.Calculate(adjustments);
        Assert.Equal(500m, result.GrossAmount);
        Assert.Equal(0m, result.DeductionsAmount);
        Assert.Single(result.Lines);
    }

    [Fact]
    public void InsuranceMinimumDoesNotRaiseZeroBasis()
    {
        var engines = new PayrollCalculationEngines();
        var policy = new PayrollInsurancePolicy
        {
            Code = "P1_INS_POL", EmployeeRate = 0.11m, EmployerRate = 0.19m,
            MinimumBasis = 2000m, MaximumBasis = 9000m
        };

        var zeroByPolicy = engines.CalculateInsurance(0m, policy);
        Assert.Equal(0m, zeroByPolicy.Basis);
        Assert.Equal(0m, zeroByPolicy.EmployeeShare);
        Assert.Equal(0m, zeroByPolicy.EmployerShare);

        var zeroByRates = engines.CalculateInsurance(0m, 0.11m, 0.19m, 2000m, 9000m);
        Assert.Equal(0m, zeroByRates.Basis);
        Assert.Equal(0m, zeroByRates.EmployeeShare);

        // دخل موجب دون الحد الأدنى ما زال يُرفع إليه كما قبل.
        var below = engines.CalculateInsurance(1000m, policy);
        Assert.Equal(2000m, below.Basis);
        Assert.Equal(220m, below.EmployeeShare);
    }
}
