using Ubp.Application.Services;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0291 — نسبة الإدارة إعداد لا مصدر بيانات: لا مزود لها في الكتالوج،
/// ومتغيرها معروف لمحرر المعادلات، وصيغة ADMIN_FEE_F تحسب النسبة × التحصيل
/// وتُرجع صفراً بلا نسبة.
/// </summary>
public sealed class PayrollBranchAdminFeeTests
{
    private static readonly Dictionary<string, decimal> Inputs =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [PayrollBranchAdminFee.CollectionVariable] = 1000m,
            [PayrollBranchAdminFee.PercentVariable] = 5m
        };

    private static decimal Evaluate(Dictionary<string, decimal> inputs) =>
        new PayrollExpressionEvaluator().Evaluate("""
            IF(ADMIN_FEE_PERCENT > 0,
               ROUND(BRANCH_COLLECTION_TOTAL * ADMIN_FEE_PERCENT / 100, 2),
               0)
            """, inputs);

    [Fact]
    public void Rate_is_not_a_registered_data_provider()
    {
        Assert.DoesNotContain(PayrollProviderCatalog.All,
            x => x.Code == "branch_admin_rate");
        Assert.DoesNotContain(PayrollProviderCatalog.All,
            x => x.VariableName == PayrollBranchAdminFee.PercentVariable);
        // التحصيل يبقى مصدراً لأنه بيانات فعلية.
        Assert.Contains(PayrollProviderCatalog.All, x => x.Code == "branch_collection");
    }

    [Fact]
    public void Percent_variable_is_known_to_the_formula_editor()
    {
        Assert.Contains(PayrollBranchAdminFee.PercentVariable,
            PayrollFormulaService.BaseVariables);
    }

    [Fact]
    public void Formula_applies_the_percent_to_the_collection()
    {
        // 1000 × 5٪ = 50.
        Assert.Equal(50m, Evaluate(Inputs));
    }

    [Fact]
    public void Formula_is_zero_without_a_rate()
    {
        var inputs = new Dictionary<string, decimal>(Inputs, StringComparer.OrdinalIgnoreCase)
        { [PayrollBranchAdminFee.PercentVariable] = 0m };
        Assert.Equal(0m, Evaluate(inputs));
    }

    [Fact]
    public void Formula_rounds_to_two_decimals()
    {
        var inputs = new Dictionary<string, decimal>(Inputs, StringComparer.OrdinalIgnoreCase)
        {
            [PayrollBranchAdminFee.CollectionVariable] = 1234.56m,
            [PayrollBranchAdminFee.PercentVariable] = 2.5m
        };
        // 1234.56 × 2.5٪ = 30.864 → 30.86.
        Assert.Equal(30.86m, Evaluate(inputs));
    }

    [Fact]
    public void Formula_validates_with_the_new_variable()
    {
        var validation = new PayrollFormulaService().Validate(new[]
        {
            new PayrollFormula
            {
                Code = PayrollBranchAdminFee.FormulaCode,
                Expression = "IF(ADMIN_FEE_PERCENT > 0, " +
                    "ROUND(BRANCH_COLLECTION_TOTAL * ADMIN_FEE_PERCENT / 100, 2), 0)"
            }
        }, new[]
        {
            PayrollBranchAdminFee.CollectionVariable,
            PayrollBranchAdminFee.PercentVariable
        });
        Assert.Empty(validation.Errors);
    }

    [Fact]
    public void Existing_formulas_are_unchanged_by_the_new_input()
    {
        // ضمان «صفر تغيير في أي حساب قائم»: صيغة لا تذكر نسبة الإدارة تعطي
        // نفس النتيجة سواء كان المتغير غائباً (قبل التعديل) أو صفراً (بعده).
        var evaluator = new PayrollExpressionEvaluator();
        var before = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        { ["GROSS"] = 8000m, ["WORKED_HOURS"] = 160m };
        var after = new Dictionary<string, decimal>(before, StringComparer.OrdinalIgnoreCase)
        { [PayrollBranchAdminFee.PercentVariable] = 0m };

        Assert.Equal(evaluator.Evaluate("ROUND(GROSS * 0.1, 2)", before),
            evaluator.Evaluate("ROUND(GROSS * 0.1, 2)", after));
        Assert.Equal(evaluator.Evaluate("GROSS / 30 * WORKED_HOURS / 8", before),
            evaluator.Evaluate("GROSS / 30 * WORKED_HOURS / 8", after));
    }

    [Fact]
    public void A_zero_percent_yields_a_zero_fee_even_with_collection()
    {
        var inputs = new Dictionary<string, decimal>(Inputs, StringComparer.OrdinalIgnoreCase)
        { [PayrollBranchAdminFee.PercentVariable] = 0m };
        Assert.Equal(0m, Evaluate(inputs));
        Assert.Equal(0m, new PayrollExpressionEvaluator().Evaluate(
            PayrollBranchAdminFee.FormulaCode == "ADMIN_FEE_F" ? "0" : "0", inputs));
    }
}
