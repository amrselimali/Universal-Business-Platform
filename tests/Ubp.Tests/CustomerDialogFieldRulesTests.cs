using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>خلايا شاشة إضافة عميل من الإعدادات (0344).</summary>
public sealed class CustomerDialogFieldRulesTests
{
    [Fact]
    public void Empty_hidden_shows_every_current_field()
    {
        Assert.True(CustomerDialogFieldRules.IsVisible("", "email"));
        Assert.True(CustomerDialogFieldRules.IsVisible(null, "opening_balances"));
        Assert.True(CustomerDialogFieldRules.IsVisible("", "custom:paper_code"));
    }

    [Fact]
    public void Unchecked_fields_are_hidden_and_mandatory_fields_stay_visible()
    {
        const string hidden = "email,notes,category,name_ar,phone,whatsapp";
        Assert.False(CustomerDialogFieldRules.IsVisible(hidden, "email"));
        Assert.False(CustomerDialogFieldRules.IsVisible(hidden, "notes"));
        Assert.True(CustomerDialogFieldRules.IsVisible(hidden, "category"));
        Assert.True(CustomerDialogFieldRules.IsVisible(hidden, "name_ar"));
        Assert.True(CustomerDialogFieldRules.IsVisible(hidden, "phone"));
        Assert.True(CustomerDialogFieldRules.IsVisible(hidden, "whatsapp"));
    }

    [Fact]
    public void Required_custom_field_stays_visible_and_normalize_strips_mandatory()
    {
        Assert.True(CustomerDialogFieldRules.IsVisible(
            "custom:paper_code", "custom:paper_code", required: true));
        Assert.Equal("custom:paper_code,email",
            CustomerDialogFieldRules.Normalize("email,category,custom:paper_code,email"));
    }
}
