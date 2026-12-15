using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0302 — بند الاستثناء على التصنيف يحدد العمود، وعلم «تجاهل نسبة ربح الصنف»
/// على بند الإيراد يجعل النسبة 100 فيبقى المبلغ = الإيراد × نسبة الموظف،
/// وبند صافي الربح يضرب في نسبة ربح المنتج كما هي، والسقف نسبة من الإيراد
/// في الحالتين. لا تغيير في أي حقل آخر من الحسم.
/// </summary>
public sealed class PayrollCommissionProfitIgnoreTests
{
    private static readonly DateOnly ExecutionDate = new(2026, 12, 1);
    private static readonly Guid CategoryId =
        Guid.Parse("0199e000-0000-7000-8000-000000000001");
    private static readonly Guid RevenueItemId =
        Guid.Parse("0199e000-0000-7000-8000-000000000002");
    private static readonly Guid ProfitItemId =
        Guid.Parse("0199e000-0000-7000-8000-000000000003");

    private static readonly IReadOnlySet<Guid> IgnoreProfit = new HashSet<Guid> { RevenueItemId };

    private static PayrollCommissionItemRule Rule() => new()
    {
        Method = PayrollCommissionMethods.Revenue, ProfitPercent = 40m,
        EmployeePercent = 0m, MaxPercentOfRevenue = 30m, IsActive = true
    };

    private static PayrollCommissionCategoryRule CategoryRule(
        decimal profitPercent = 40m, decimal maxPercent = 30m) => new()
    {
        CategoryId = CategoryId, Method = PayrollCommissionMethods.Revenue,
        ProfitPercent = profitPercent, EmployeePercent = 0m,
        MaxPercentOfRevenue = maxPercent,
        IsActive = true, EffectiveFrom = new DateOnly(2026, 1, 1)
    };

    private static PayrollCommissionEmployeeCategoryException Exception(
        Guid? payrollItemId, decimal percent = 15m) => new()
    {
        IsActive = true, EmployeePercent = percent, PayrollItemId = payrollItemId
    };

    private static PayrollCommissionCandidate Candidate(decimal revenue = 1000m) =>
        new() { Revenue = revenue, Quantity = 1m, ExecutionDate = ExecutionDate };

    private static decimal Amount(Guid? target, decimal percent = 15m,
        IReadOnlySet<Guid>? ignore = null)
    {
        var resolved = PayrollCommissionResolution.Resolve(null, CategoryRule(), null,
            Exception(target, percent), ExecutionDate, ignore ?? IgnoreProfit);
        Assert.NotNull(resolved);
        return PayrollCommissionMath.Compute(resolved!.ToEffectiveRule(), null, Candidate());
    }

    private static PayrollCommissionResolvedRule Resolved(Guid? target) =>
        PayrollCommissionResolution.Resolve(null, CategoryRule(), null, Exception(target),
            ExecutionDate, IgnoreProfit)!;

    [Fact]
    public void Revenue_item_employee_ignores_the_product_profit_percent()
    {
        // 1000 × 100٪ (تجاهل) × 15٪ = 150 — والسقف 1000×30٪ = 300 فلا يمسّه.
        Assert.Equal(150m, Amount(RevenueItemId));
        Assert.Equal(RevenueItemId, Resolved(RevenueItemId).PayrollItemId);
        Assert.Equal(100m, Resolved(RevenueItemId).ProfitPercent);
    }

    [Fact]
    public void Net_profit_item_employee_uses_the_product_profit_percent()
    {
        // 1000 × 40٪ × 15٪ = 60 — والسقف 300 فلا يمسّه.
        Assert.Equal(60m, Amount(ProfitItemId));
        Assert.Equal(ProfitItemId, Resolved(ProfitItemId).PayrollItemId);
        Assert.Equal(40m, Resolved(ProfitItemId).ProfitPercent);
    }

    [Fact]
    public void The_revenue_cap_applies_in_both_columns()
    {
        // نسبة موظف 40٪: إيراد مباشر = 400 مقفول بـ300، وصافي ربح = 160 بلا حد.
        Assert.Equal(300m, Amount(RevenueItemId, 40m));
        Assert.Equal(160m, Amount(ProfitItemId, 40m));
    }

    [Fact]
    public void Exception_without_a_target_keeps_the_rule_target()
    {
        var rule = Rule();
        rule.PayrollItemId = ProfitItemId;
        var resolved = PayrollCommissionResolution.Resolve(rule, null, null,
            Exception(null), ExecutionDate, IgnoreProfit)!;
        Assert.Equal(ProfitItemId, resolved.PayrollItemId);
        Assert.Equal(40m, resolved.ProfitPercent);
    }

    [Fact]
    public void Exception_target_also_applies_when_the_item_rule_wins()
    {
        // قاعدة الصنف هي الفائزة، والبند من استثناء التصنيف كما اتفق.
        var rule = Rule();
        rule.PayrollItemId = ProfitItemId;
        var resolved = PayrollCommissionResolution.Resolve(rule, null, null,
            Exception(RevenueItemId), ExecutionDate, IgnoreProfit)!;
        Assert.Equal(PayrollCommissionScopes.Item, resolved.Scope);
        Assert.Equal(RevenueItemId, resolved.PayrollItemId);
        Assert.Equal(100m, resolved.ProfitPercent);
    }

    [Fact]
    public void Other_resolved_fields_are_untouched()
    {
        var resolved = Resolved(RevenueItemId);
        Assert.Equal(15m, resolved.EmployeePercent);
        Assert.Equal(30m, resolved.MaxPercentOfRevenue);
        Assert.Equal(PayrollCommissionMethods.Revenue, resolved.Method);
        Assert.False(resolved.IsExcluded);
    }

    [Fact]
    public void Reported_revenue_scenario_is_capped_at_the_product_maximum()
    {
        // حالة هبه: إيراد 1800، ربح 50٪، موظف 20٪، حد 15٪، والبند المستهدف
        // عليه العلم → 1800 × 100٪ × 20٪ = 360 مقصوصة بـ 270.
        var rule = CategoryRule(profitPercent: 50m, maxPercent: 15m);
        var resolved = PayrollCommissionResolution.Resolve(null, rule, null,
            Exception(RevenueItemId, 20m), ExecutionDate, IgnoreProfit)!;
        Assert.Equal(100m, resolved.ProfitPercent);
        Assert.Equal(270m, PayrollCommissionMath.Compute(
            resolved.ToEffectiveRule(), null, Candidate(1800m)));
    }

    [Fact]
    public void Reported_net_profit_scenario_keeps_the_product_percent()
    {
        // موظف صافي ربح 50٪: 1000 × 50٪ × 50٪ = 250، والحد 25٪ = 250 فلا يغيّر.
        var rule = CategoryRule(profitPercent: 50m, maxPercent: 25m);
        var resolved = PayrollCommissionResolution.Resolve(null, rule, null,
            Exception(ProfitItemId, 50m), ExecutionDate, IgnoreProfit)!;
        Assert.Equal(50m, resolved.ProfitPercent);
        Assert.Equal(250m, PayrollCommissionMath.Compute(
            resolved.ToEffectiveRule(), null, Candidate(1000m)));
    }
}
