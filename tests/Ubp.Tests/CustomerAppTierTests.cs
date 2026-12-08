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
    [InlineData(0, "member", "silver", 5000)]
    [InlineData(4999.99, "member", "silver", 0.01)]
    [InlineData(5000, "silver", "gold", 10000)]
    [InlineData(20000, "gold", "platinum", 20000)]
    [InlineData(40000, "platinum", null, null)]
    public void TierAndRemainingFollowThresholds(decimal paid, string tier, string? next, double? remaining)
    {
        var m = CustomerAppTiers.Resolve(paid, Settings);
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
