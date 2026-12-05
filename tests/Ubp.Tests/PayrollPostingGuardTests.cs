using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حارس العملة الواحدة قبل الترحيل (المواصفة بند 2): دورة مختلطة العملات تُرفض
/// برسالة تسمّي العملات، بلا قاعدة بيانات.
/// </summary>
public sealed class PayrollPostingGuardTests
{
    private static PayrollResult Result(string currency, decimal net = 1000m) => new()
    {
        Id = Guid.CreateVersion7(), PayrollRunId = Guid.CreateVersion7(),
        EmployeeId = Guid.CreateVersion7(), CurrencyCode = currency,
        GrossAmount = net, DeductionsAmount = 0, NetAmount = net, CalculationVersion = "test"
    };

    [Fact]
    public void A_single_currency_passes()
    {
        PayrollPostingGuards.EnsureSingleCurrency(new[] { Result("EGP"), Result("EGP") });
    }

    [Fact]
    public void Mixed_currencies_are_rejected_with_a_named_error()
    {
        var error = Assert.Throws<ValidationAppException>(() =>
            PayrollPostingGuards.EnsureSingleCurrency(new[] { Result("EGP"), Result("USD") }));

        Assert.Equal("validation.payroll_run_multi_currency", error.Code);
        Assert.Equal("EGP / USD", error.Args["currencies"]);
    }

    [Fact]
    public void Currency_codes_differ_only_by_case_or_whitespace_are_not_a_conflict()
    {
        PayrollPostingGuards.EnsureSingleCurrency(new[] { Result("EGP"), Result(" egp ") });
        PayrollPostingGuards.EnsureSingleCurrency(new[] { Result(""), Result("EGP") });
    }
}
