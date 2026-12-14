using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 2 — العمولات وأجر الجلسة (0287): حساب العمولة بالكمية وبنسبة
/// الإيراد المركّبة وكلاهما، وتغلب استثناء الموظف على الصنف على القاعدة
/// العامة، ومعيار اكتمال التحصيل، وبقاء كل شيء معطّلاً افتراضياً.
/// </summary>
public sealed class PayrollCommissionPhase2Tests
{
    private static PayrollCommissionCandidate Candidate(decimal quantity = 10m,
        decimal meterUnits = 500m, decimal revenue = 1000m) => new()
    {
        Quantity = quantity, MeterUnits = meterUnits, Revenue = revenue
    };

    [Fact]
    public void Defaults_are_disabled_and_preserve_existing_behavior()
    {
        var settings = new PayrollCommissionSettings();
        Assert.False(settings.IsEnabled);
        Assert.False(settings.HoldUncollectedEnabled);
        Assert.Equal(PayrollCommissionProviderModes.ZeroWhenCommission,
            settings.ExecutionProviderMode);
        Assert.Equal(PayrollSessionFeeGuardModes.Warning, settings.SessionFeeGuardMode);
    }

    [Fact]
    public void Revenue_commission_is_revenue_times_profit_times_employee_percent()
    {
        // إيراد 1000 × ربح صنف 50٪ × نسبة موظف 20٪ = 100.
        var rule = new PayrollCommissionItemRule
        {
            Method = PayrollCommissionMethods.Revenue,
            ProfitPercent = 50m, EmployeePercent = 20m
        };
        Assert.Equal(100m, PayrollCommissionMath.Compute(rule, null, Candidate()));
    }

    [Fact]
    public void Quantity_commission_uses_quantity_or_meter_units_by_rule()
    {
        var byQuantity = new PayrollCommissionItemRule
        {
            Method = PayrollCommissionMethods.Quantity,
            QuantityBasis = PayrollCommissionQuantityBases.Quantity, UnitValue = 3m
        };
        Assert.Equal(30m, PayrollCommissionMath.Compute(byQuantity, null, Candidate()));

        // نبضات: وحدات عدّاد 500 × قيمة نبضة 0.5 = 250.
        var byMeter = new PayrollCommissionItemRule
        {
            Method = PayrollCommissionMethods.Quantity,
            QuantityBasis = PayrollCommissionQuantityBases.MeterUnits, UnitValue = 0.5m
        };
        Assert.Equal(250m, PayrollCommissionMath.Compute(byMeter, null, Candidate()));
    }

    [Fact]
    public void Both_method_sums_quantity_and_revenue_parts()
    {
        var rule = new PayrollCommissionItemRule
        {
            Method = PayrollCommissionMethods.Both, ProfitPercent = 50m,
            EmployeePercent = 20m, UnitValue = 3m
        };
        Assert.Equal(130m, PayrollCommissionMath.Compute(rule, null, Candidate()));
    }

    [Fact]
    public void Employee_exception_overrides_general_rate_and_unit_value()
    {
        var rule = new PayrollCommissionItemRule
        {
            Method = PayrollCommissionMethods.Both, ProfitPercent = 50m,
            EmployeePercent = 20m, UnitValue = 3m
        };
        // نسبة خاصة 30٪ فقط: الإيراد 150 + الكمية بالعام 30 = 180.
        var percentOnly = new PayrollCommissionEmployeeException
        { EmployeePercent = 30m, IsActive = true };
        Assert.Equal(180m, PayrollCommissionMath.Compute(rule, percentOnly, Candidate()));

        // قيمة وحدة خاصة 5 فقط: الإيراد بالعام 100 + الكمية 50 = 150.
        var unitOnly = new PayrollCommissionEmployeeException
        { UnitValue = 5m, IsActive = true };
        Assert.Equal(150m, PayrollCommissionMath.Compute(rule, unitOnly, Candidate()));

        // استثناء معطّل لا يغلب شيئاً.
        var inactive = new PayrollCommissionEmployeeException
        { EmployeePercent = 90m, UnitValue = 90m, IsActive = false };
        Assert.Equal(130m, PayrollCommissionMath.Compute(rule, inactive, Candidate()));
    }

    [Fact]
    public void Reversal_line_claws_back_commission_with_signed_values()
    {
        var rule = new PayrollCommissionItemRule
        {
            Method = PayrollCommissionMethods.Revenue,
            ProfitPercent = 50m, EmployeePercent = 20m
        };
        Assert.Equal(-100m, PayrollCommissionMath.Compute(rule, null,
            Candidate(revenue: -1000m)));
    }

    [Fact]
    public void Collection_criterion_respects_configured_tolerance()
    {
        Assert.True(PayrollCommissionMath.IsCollected(0m, 0m));
        Assert.False(PayrollCommissionMath.IsCollected(0.01m, 0m));
        Assert.True(PayrollCommissionMath.IsCollected(5m, 5m));
        Assert.False(PayrollCommissionMath.IsCollected(5.01m, 5m));
    }
}
