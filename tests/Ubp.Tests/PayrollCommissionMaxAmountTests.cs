using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0297 — حد أقصى اختياري لعمولة العملية الواحدة في القاعدة العامة
/// (صنف وتبويب) وفي استثناءات الموظفين، وحد الاستثناء يتقدم على حد
/// القاعدة، وغيابهما يعني بلا حد أقصى افتراضياً.
/// </summary>
public sealed class PayrollCommissionMaxAmountTests
{
    private static readonly DateOnly ExecutionDate = new(2026, 12, 1);
    private static readonly Guid CategoryId =
        Guid.Parse("0199c1a4-0000-7000-8000-000000000001");

    private static PayrollCommissionCandidate Candidate(decimal revenue = 1000m) =>
        new() { Revenue = revenue, Quantity = 10m, ExecutionDate = ExecutionDate };

    private static PayrollCommissionItemRule ItemRule(decimal? maxAmount) => new()
    {
        Method = PayrollCommissionMethods.Revenue,
        ProfitPercent = 50m, EmployeePercent = 20m,
        MaxAmount = maxAmount, IsActive = true
    };

    [Fact]
    public void No_cap_anywhere_means_no_maximum_by_default()
    {
        // إيراد 1000 × ربح 50٪ × موظف 20٪ = 100 بلا أي حد.
        Assert.Equal(100m, PayrollCommissionMath.Compute(
            ItemRule(null), null, Candidate()));
        var exception = new PayrollCommissionEmployeeException { IsActive = true };
        Assert.Equal(100m, PayrollCommissionMath.Compute(
            ItemRule(null), exception, Candidate()));
    }

    [Fact]
    public void General_rule_cap_stops_the_commission()
    {
        Assert.Equal(60m, PayrollCommissionMath.Compute(
            ItemRule(60m), null, Candidate()));
        // حد أعلى من العمولة لا يغيرها.
        Assert.Equal(100m, PayrollCommissionMath.Compute(
            ItemRule(150m), null, Candidate()));
    }

    [Fact]
    public void Exception_cap_beats_the_general_rule_cap()
    {
        var exception = new PayrollCommissionEmployeeException
        { MaxAmount = 40m, IsActive = true };
        Assert.Equal(40m, PayrollCommissionMath.Compute(
            ItemRule(60m), exception, Candidate()));

        // استثناء بلا حد يقع على حد القاعدة العامة.
        var noCap = new PayrollCommissionEmployeeException
        { EmployeePercent = 20m, IsActive = true };
        Assert.Equal(60m, PayrollCommissionMath.Compute(
            ItemRule(60m), noCap, Candidate()));

        // استثناء معطّل لا يفرض حده.
        var inactive = new PayrollCommissionEmployeeException
        { MaxAmount = 10m, IsActive = false };
        Assert.Equal(60m, PayrollCommissionMath.Compute(
            ItemRule(60m), inactive, Candidate()));
    }

    [Fact]
    public void Category_rule_and_category_exception_caps_resolve()
    {
        var categoryRule = new PayrollCommissionCategoryRule
        {
            CategoryId = CategoryId, Method = PayrollCommissionMethods.Revenue,
            ProfitPercent = 100m, EmployeePercent = 10m, MaxAmount = 70m,
            IsActive = true, EffectiveFrom = ExecutionDate
        };
        var resolved = PayrollCommissionResolution.Resolve(
            null, categoryRule, null, null, ExecutionDate);
        Assert.Equal(70m, resolved!.MaxAmount);
        Assert.Equal(70m, PayrollCommissionMath.Compute(
            resolved.ToEffectiveRule(), null, Candidate()));

        // حد استثناء الموظف على التبويب يتقدم على حد قاعدة التبويب.
        var categoryException = new PayrollCommissionEmployeeCategoryException
        { CategoryId = CategoryId, MaxAmount = 30m, IsActive = true };
        var withException = PayrollCommissionResolution.Resolve(
            null, categoryRule, null, categoryException, ExecutionDate);
        Assert.Equal(30m, withException!.MaxAmount);
        Assert.Equal(30m, PayrollCommissionMath.Compute(
            withException.ToEffectiveRule(), null, Candidate()));
    }

    [Fact]
    public void Item_exception_cap_beats_category_exception_cap()
    {
        var categoryRule = new PayrollCommissionCategoryRule
        {
            CategoryId = CategoryId, Method = PayrollCommissionMethods.Revenue,
            ProfitPercent = 100m, EmployeePercent = 10m, MaxAmount = 70m,
            IsActive = true, EffectiveFrom = ExecutionDate
        };
        var itemException = new PayrollCommissionEmployeeException
        { MaxAmount = 25m, IsActive = true };
        var categoryException = new PayrollCommissionEmployeeCategoryException
        { CategoryId = CategoryId, MaxAmount = 30m, IsActive = true };
        var resolved = PayrollCommissionResolution.Resolve(
            null, categoryRule, itemException, categoryException, ExecutionDate);
        Assert.Equal(25m, resolved!.MaxAmount);
    }

    [Fact]
    public void Reversal_line_cap_keeps_the_sign()
    {
        Assert.Equal(-60m, PayrollCommissionMath.Compute(
            ItemRule(60m), null, Candidate(revenue: -1000m)));
    }

    [Fact]
    public void Category_rule_form_carries_the_cap_both_ways()
    {
        var stored = new PayrollCommissionCategoryRule { MaxAmount = 55m };
        var form = PayrollCommissionRuleForm.FromCategoryRule(stored);
        Assert.Equal(55m, form.MaxAmount);
        form.MaxAmount = 45m;
        var saved = new PayrollCommissionCategoryRule();
        PayrollCommissionRuleForm.ApplyToCategoryRule(form, saved);
        Assert.Equal(45m, saved.MaxAmount);
    }
}
