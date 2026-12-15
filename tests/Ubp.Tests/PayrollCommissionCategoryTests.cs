using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0290 — حسم القاعدة بين قاعدة الصنف وقاعدة التصنيف واستثناءات الموظفين:
/// الأخص أولاً، وقاعدة التصنيف لا تُطبَّق قبل تاريخ سريانها (منع الإفراج
/// الرجعي)، والصنف بلا قاعدة يبقى معلّقاً بلا صفر صامت.
/// </summary>
public sealed class PayrollCommissionCategoryTests
{
    private static readonly DateOnly ExecutionDate = new(2026, 12, 1);
    private static readonly Guid CategoryId = Guid.Parse("0199c1a4-0000-7000-8000-000000000001");

    private static PayrollCommissionCandidate Candidate(decimal revenue = 1000m,
        decimal quantity = 10m) => new()
    {
        Revenue = revenue, Quantity = quantity, ExecutionDate = ExecutionDate,
        CategoryId = CategoryId
    };

    private static PayrollCommissionItemRule ItemRule(decimal profitPercent = 50m,
        decimal employeePercent = 20m, bool excluded = false) => new()
    {
        Id = Guid.Parse("0199c1a4-0000-7000-8000-0000000000a1"),
        Method = PayrollCommissionMethods.Revenue, ProfitPercent = profitPercent,
        EmployeePercent = employeePercent, IsExcluded = excluded, IsActive = true
    };

    private static PayrollCommissionCategoryRule CategoryRule(DateOnly effectiveFrom,
        decimal profitPercent = 100m, decimal employeePercent = 10m, bool excluded = false,
        string method = PayrollCommissionMethods.Revenue,
        decimal unitValue = 0m) => new()
    {
        Id = Guid.Parse("0199c1a4-0000-7000-8000-0000000000c1"),
        CategoryId = CategoryId, Method = method, ProfitPercent = profitPercent,
        EmployeePercent = employeePercent, UnitValue = unitValue, IsExcluded = excluded,
        IsActive = true, EffectiveFrom = effectiveFrom
    };

    private static decimal Amount(PayrollCommissionResolvedRule resolved,
        PayrollCommissionCandidate candidate) =>
        PayrollCommissionMath.Compute(resolved.ToEffectiveRule(), null, candidate);

    [Fact]
    public void Category_rule_applies_when_the_item_has_no_rule()
    {
        var resolved = PayrollCommissionResolution.Resolve(null,
            CategoryRule(ExecutionDate), null, null, ExecutionDate);

        Assert.NotNull(resolved);
        Assert.Equal(PayrollCommissionScopes.Category, resolved!.Scope);
        Assert.Equal(CategoryId, resolved.CategoryId);
        // إيراد 1000 × ربح 100٪ × نسبة 10٪ = 100.
        Assert.Equal(100m, Amount(resolved, Candidate()));
    }

    [Fact]
    public void Item_rule_beats_the_category_rule()
    {
        var resolved = PayrollCommissionResolution.Resolve(ItemRule(),
            CategoryRule(ExecutionDate), null, null, ExecutionDate);

        Assert.Equal(PayrollCommissionScopes.Item, resolved!.Scope);
        // إيراد 1000 × ربح 50٪ × نسبة 20٪ = 100 (قاعدة الصنف لا قاعدة التصنيف).
        Assert.Equal(100m, Amount(resolved, Candidate()));
    }

    [Fact]
    public void No_rule_at_all_leaves_the_line_held()
    {
        Assert.Null(PayrollCommissionResolution.Resolve(null, null, null, null, ExecutionDate));
    }

    [Fact]
    public void Category_rule_is_not_applied_before_its_effective_date()
    {
        var later = ExecutionDate.AddDays(1);
        var resolved = PayrollCommissionResolution.Resolve(null,
            CategoryRule(later), null, null, ExecutionDate);

        Assert.Null(resolved);
        Assert.False(PayrollCommissionResolution.AppliesOn(CategoryRule(later), ExecutionDate));
        Assert.True(PayrollCommissionResolution.AppliesOn(CategoryRule(later), later));
    }

    [Fact]
    public void Category_rule_applies_on_the_effective_date_itself()
    {
        Assert.NotNull(PayrollCommissionResolution.Resolve(null,
            CategoryRule(ExecutionDate), null, null, ExecutionDate));
    }

    [Fact]
    public void Inactive_category_rule_is_ignored()
    {
        var rule = CategoryRule(ExecutionDate);
        rule.IsActive = false;
        Assert.Null(PayrollCommissionResolution.Resolve(null, rule, null, null, ExecutionDate));
    }

    [Fact]
    public void Explicit_item_exclusion_beats_a_category_rule_that_grants()
    {
        var resolved = PayrollCommissionResolution.Resolve(ItemRule(excluded: true),
            CategoryRule(ExecutionDate), null, null, ExecutionDate);

        Assert.True(resolved!.IsExcluded);
        Assert.Equal(PayrollCommissionScopes.Item, resolved.Scope);
    }

    [Fact]
    public void Explicit_category_exclusion_holds_the_line()
    {
        var resolved = PayrollCommissionResolution.Resolve(null,
            CategoryRule(ExecutionDate, excluded: true), null, null, ExecutionDate);

        Assert.True(resolved!.IsExcluded);
        Assert.Equal(PayrollCommissionScopes.Category, resolved.Scope);
    }

    [Fact]
    public void Item_exception_overrides_the_general_percent_of_a_category_rule()
    {
        var itemException = new PayrollCommissionEmployeeException
        { EmployeePercent = 30m, IsActive = true };
        var resolved = PayrollCommissionResolution.Resolve(null,
            CategoryRule(ExecutionDate), itemException, null, ExecutionDate);

        // إيراد 1000 × ربح 100٪ × نسبة الاستثناء 30٪ = 300.
        Assert.Equal(300m, Amount(resolved!, Candidate()));
    }

    [Fact]
    public void Category_exception_overrides_the_general_percent()
    {
        var categoryException = new PayrollCommissionEmployeeCategoryException
        { EmployeePercent = 40m, IsActive = true };
        var resolved = PayrollCommissionResolution.Resolve(null,
            CategoryRule(ExecutionDate), null, categoryException, ExecutionDate);

        Assert.Equal(400m, Amount(resolved!, Candidate()));
    }

    [Fact]
    public void Item_exception_beats_the_category_exception()
    {
        var itemException = new PayrollCommissionEmployeeException
        { EmployeePercent = 30m, IsActive = true };
        var categoryException = new PayrollCommissionEmployeeCategoryException
        { EmployeePercent = 40m, IsActive = true };
        var resolved = PayrollCommissionResolution.Resolve(null,
            CategoryRule(ExecutionDate), itemException, categoryException, ExecutionDate);

        Assert.Equal(300m, Amount(resolved!, Candidate()));
    }

    [Fact]
    public void Empty_exception_field_falls_back_to_the_value_beneath_it()
    {
        // استثناء بنسبة فقط: قيمة الوحدة تبقى على قيمة القاعدة.
        var itemException = new PayrollCommissionEmployeeException
        { EmployeePercent = 30m, UnitValue = null, IsActive = true };
        var resolved = PayrollCommissionResolution.Resolve(null,
            CategoryRule(ExecutionDate, method: PayrollCommissionMethods.Both,
                employeePercent: 10m, unitValue: 2m),
            itemException, null, ExecutionDate);

        // كمية 10 × قيمة وحدة 2 = 20، + إيراد 1000 × ربح 100٪ × 30٪ = 300.
        Assert.Equal(320m, Amount(resolved!, Candidate()));
    }

    [Fact]
    public void Category_rule_keeps_its_quantity_basis_and_unit_value()
    {
        var resolved = PayrollCommissionResolution.Resolve(null,
            CategoryRule(ExecutionDate, method: PayrollCommissionMethods.Quantity,
                unitValue: 1.5m), null, null, ExecutionDate);

        Assert.Equal(PayrollCommissionMethods.Quantity, resolved!.Method);
        // كمية 10 × 1.5 = 15.
        Assert.Equal(15m, Amount(resolved, Candidate()));
    }

    [Fact]
    public void Inactive_exception_is_ignored()
    {
        var itemException = new PayrollCommissionEmployeeException
        { EmployeePercent = 30m, IsActive = false };
        var resolved = PayrollCommissionResolution.Resolve(null,
            CategoryRule(ExecutionDate), itemException, null, ExecutionDate);

        Assert.Equal(100m, Amount(resolved!, Candidate()));
    }

    /// <summary>
    /// ربط نموذج الشاشة: تعديل قاعدة تصنيف يملأ الحقول الظاهرة بقيمها،
    /// وحفظها ينقل القيم المدخلة إليها فلا تُحفظ بالافتراضيات 100/0/0.
    /// </summary>
    [Fact]
    public void Category_rule_form_round_trips_entered_values()
    {
        var stored = new PayrollCommissionCategoryRule
        {
            Method = PayrollCommissionMethods.Both,
            QuantityBasis = PayrollCommissionQuantityBases.MeterUnits,
            ProfitPercent = 50m, EmployeePercent = 30m, UnitValue = 2.5m,
            IsExcluded = true, IsActive = false
        };
        var form = PayrollCommissionRuleForm.FromCategoryRule(stored);
        Assert.Equal(PayrollCommissionMethods.Both, form.Method);
        Assert.Equal(50m, form.ProfitPercent);
        Assert.Equal(30m, form.EmployeePercent);
        Assert.Equal(2.5m, form.UnitValue);
        Assert.True(form.IsExcluded);
        Assert.False(form.IsActive);

        form.ProfitPercent = 40m;
        form.EmployeePercent = 25m;
        form.UnitValue = 3m;
        form.IsExcluded = false;
        form.IsActive = true;
        var saved = new PayrollCommissionCategoryRule();
        PayrollCommissionRuleForm.ApplyToCategoryRule(form, saved);
        Assert.Equal(40m, saved.ProfitPercent);
        Assert.Equal(25m, saved.EmployeePercent);
        Assert.Equal(3m, saved.UnitValue);
        Assert.False(saved.IsExcluded);
        Assert.True(saved.IsActive);
    }
}
