using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// نقطة البيع: «السعر» و«الإجمالي» بديلان لبعضهما — إدخال الإجمالي يشتق السعر (÷ الكمية و÷ نسبة
/// الضريبة عند إضافتها)، وإدخال السعر يعطي نفس الإجمالي بلا فرق تقريب — 0221.
/// </summary>
public sealed class PosPricingTests
{
    [Fact]
    public void Price_times_quantity_gives_total_without_tax()
    {
        Assert.Equal(300m, PosPricing.TotalFromPrice(100m, 3m, 0m, false));
    }

    [Fact]
    public void Totals_derive_unit_price_and_round_back_to_the_entered_total()
    {
        var price = PosPricing.PriceFromTotal(100m, 3m, 0m, false);
        Assert.Equal(33.333333333m, price);
        Assert.Equal(100m, PosPricing.TotalFromPrice(price, 3m, 0m, false));
    }

    [Fact]
    public void Inclusive_tax_total_equals_price_times_quantity()
    {
        // سعر 100 شامل ضريبة 14% ⇒ الإجمالي 100 (الضريبة داخله).
        Assert.Equal(100m, PosPricing.TotalFromPrice(100m, 1m, 14m, true));
        // إجمالي 114 شامل ⇒ السعر 114 (لا يُضاف شيء فوقه).
        Assert.Equal(114m, PosPricing.PriceFromTotal(114m, 1m, 14m, true));
    }

    [Fact]
    public void Added_tax_total_is_derived_back_to_the_same_total()
    {
        // إجمالي 114 وصريبة 14% تُضاف على السعر ⇒ السعر 100، والإجمالي 114.
        var price = PosPricing.PriceFromTotal(114m, 1m, 14m, false);
        Assert.Equal(100m, price);
        Assert.Equal(114m, PosPricing.TotalFromPrice(price, 1m, 14m, false));
    }

    [Fact]
    public void Zero_quantity_or_negative_total_yields_zero_price()
    {
        Assert.Equal(0m, PosPricing.PriceFromTotal(500m, 0m, 0m, false));
        Assert.Equal(0m, PosPricing.PriceFromTotal(-50m, 2m, 0m, false));
    }
}