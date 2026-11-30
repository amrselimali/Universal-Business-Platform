using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// عقد عمولة التحصيل: العمولة **داخل** إجمالي المدفوع (gross × النسبة ÷ (100 + النسبة)) — نفس معادلة
/// إيصالات POS وترحيل الخادم. والمبلغ الصافي المطلوب + عمولته يعيد الصافي نفسه تمامًا، فلا يظهر
/// خطأ «المبلغ المحصل أكبر من إجمالي الخدمات المحددة» عند تحصيل خدمة محجوزة بعمولة.
/// </summary>
public sealed class TreasuryFeeRuleTests
{
    [Fact]
    public void Fee_is_inside_the_gross_not_on_top()
    {
        // 100 بـ 1% ⇒ عمولة 0.99 وصافي 99.01 (كما في اختبارات إيصالات POS).
        Assert.Equal(0.99m, TreasuryFeeRules.CollectionFee(100m, 1m));
        Assert.Equal(99.01m, TreasuryFeeRules.Net(100m, 0.99m));
    }

    [Theory]
    [InlineData(1100.00, 1.00)]
    [InlineData(1100.00, 1.01)]
    [InlineData(150.00, 2.50)]
    [InlineData(33.33, 2.00)]
    [InlineData(99.99, 0.50)]
    [InlineData(0.01, 3.00)]
    public void Net_plus_its_fee_returns_exactly_the_net(double net, double percent)
    {
        var netAmount = (decimal)net;
        var percentValue = (decimal)percent;
        var gross = Math.Round(netAmount * (100m + percentValue) / 100m, 2,
            MidpointRounding.AwayFromZero);

        var fee = TreasuryFeeRules.CollectionFee(gross, percentValue);

        Assert.Equal(netAmount, TreasuryFeeRules.Net(gross, fee));
    }

    [Fact]
    public void Zero_percent_means_no_fee() =>
        Assert.Equal(0m, TreasuryFeeRules.CollectionFee(250m, 0m));
}
