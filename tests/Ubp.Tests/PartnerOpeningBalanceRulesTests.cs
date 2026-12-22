using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// شرط شاشة إضافة العميل: أرصدة افتتاحية أو قرار «لا يوجد رصيد افتتاحي»، وليس الاثنان.
/// </summary>
public sealed class PartnerOpeningBalanceRulesTests
{
    [Fact]
    public void No_opening_balance_requires_an_explicit_decision()
    {
        Assert.Equal("validation.opening_balance_required",
            PartnerOpeningBalanceRules.Validate(false, 0));
        Assert.Null(PartnerOpeningBalanceRules.Validate(true, 0));
    }

    [Fact]
    public void Opening_balances_and_the_no_balance_switch_are_mutually_exclusive()
    {
        Assert.Equal("validation.opening_balance_exclusive",
            PartnerOpeningBalanceRules.Validate(true, 1));
        Assert.Null(PartnerOpeningBalanceRules.Validate(false, 1));
    }

    [Fact]
    public void Legacy_calls_without_a_decision_keep_working()
    {
        Assert.Null(PartnerOpeningBalanceRules.Validate(null, 0));
        Assert.Null(PartnerOpeningBalanceRules.Validate(null, 2));
    }

    [Fact]
    public void Direct_edit_lines_follow_the_same_creation_rules()
    {
        Assert.Null(PartnerOpeningBalanceRules.ValidateLine(1, 100, 0));
        Assert.Null(PartnerOpeningBalanceRules.ValidateLine(2.5m, 40, 100));
        Assert.Equal("validation.quantity_invalid",
            PartnerOpeningBalanceRules.ValidateLine(0, 100, 0));
        Assert.Equal("validation.price_invalid",
            PartnerOpeningBalanceRules.ValidateLine(1, -1, 0));
        Assert.Equal("validation.paid_exceeds_total",
            PartnerOpeningBalanceRules.ValidateLine(1, 100, 100.01m));
        Assert.Equal("validation.paid_exceeds_total",
            PartnerOpeningBalanceRules.ValidateLine(1, 100, -0.01m));
    }

    [Fact]
    public void Due_is_entered_directly_and_paid_is_derived()
    {
        // مستحق كامل: لا شيء مسدد. جزئي: الباقي مسدد داخليًا. صفر: مسدد كله.
        Assert.Null(PartnerOpeningBalanceRules.ValidateDueLine(2, 50, 100));
        Assert.Equal(0, PartnerOpeningBalanceRules.PaidFromDue(2, 50, 100));
        Assert.Null(PartnerOpeningBalanceRules.ValidateDueLine(2, 50, 40));
        Assert.Equal(60, PartnerOpeningBalanceRules.PaidFromDue(2, 50, 40));
        Assert.Null(PartnerOpeningBalanceRules.ValidateDueLine(2, 50, 0));
        Assert.Equal(100, PartnerOpeningBalanceRules.PaidFromDue(2, 50, 0));
        // فوق الإجمالي أو سالب مرفوض.
        Assert.Equal("validation.due_exceeds_total",
            PartnerOpeningBalanceRules.ValidateDueLine(2, 50, 100.01m));
        Assert.Equal("validation.due_exceeds_total",
            PartnerOpeningBalanceRules.ValidateDueLine(2, 50, -0.01m));
    }
}
