using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>المرحلة 3 (0288) — وحدات نقية: تفصيل الفئات النقدية واسم بند القسيمة.</summary>
public sealed class PayrollValidationPhase3Tests
{
    private static PayrollCashDenomination Denom(decimal value, bool enabled = true) =>
        new() { Value = value, IsEnabled = enabled };

    [Fact]
    public void Cash_breakdown_uses_largest_enabled_denominations_with_remainder()
    {
        var (lines, remainder) = PayrollCashBreakdown.Compute(387.60m,
            new[] { Denom(200), Denom(100), Denom(50), Denom(20), Denom(10),
                    Denom(5), Denom(1), Denom(0.5m), Denom(0.25m, enabled: false) });
        Assert.Equal(200m, lines[0].Value);
        Assert.Equal(1, lines[0].Count);
        Assert.Equal(387.50m, lines.Sum(l => l.Total));
        Assert.Equal(0.10m, remainder);
    }

    [Fact]
    public void Cash_breakdown_of_zero_is_empty()
    {
        var (lines, remainder) = PayrollCashBreakdown.Compute(0m,
            new[] { Denom(100) });
        Assert.Empty(lines);
        Assert.Equal(0m, remainder);
    }

    [Fact]
    public void Payslip_display_name_prefers_item_name_over_code()
    {
        var row = new PayrollPayslipRow
        {
            ItemCode = "BASIC", ItemNameAr = "الراتب الأساسي", ItemNameEn = "Basic"
        };
        Assert.Equal("الراتب الأساسي", row.DisplayName());
        Assert.Equal("Basic", row.DisplayName(arabic: false));
        Assert.Equal("BASIC", new PayrollPayslipRow { ItemCode = "BASIC" }.DisplayName());
    }
}
