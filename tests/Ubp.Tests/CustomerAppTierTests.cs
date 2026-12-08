using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>مستويات عضوية تطبيق العملاء (0279) من إجمالي المدفوع.</summary>
public class CustomerAppTierTests
{
    private static readonly CustomerAppSettings Settings = new()
    {
        SilverFrom = 5000m, GoldFrom = 15000m, PlatinumFrom = 40000m
    };

    [Theory]
    [InlineData(0.0, "member", "silver", 5000.0)]
    [InlineData(4999.99, "member", "silver", 0.01)]
    [InlineData(5000.0, "silver", "gold", 10000.0)]
    [InlineData(20000.0, "gold", "platinum", 20000.0)]
    [InlineData(40000.0, "platinum", null, null)]
    public void TierAndRemainingFollowThresholds(double paidValue, string tier, string? next, double? remaining)
    {
        var m = CustomerAppTiers.Resolve((decimal)paidValue, Settings);
        Assert.Equal(tier, m.Tier);
        Assert.Equal(next, m.NextTier);
        Assert.Equal(remaining is null ? null : (decimal)remaining.Value, m.RemainingToNext);
    }

    [Fact]
    public void LockedOfferRankComparesTiers()
    {
        Assert.True(CustomerAppTiers.Rank("silver") < CustomerAppTiers.Rank("gold"));
        Assert.Equal(0, CustomerAppTiers.Rank(null));
        Assert.Equal(0, CustomerAppTiers.Rank("member"));
    }
}
