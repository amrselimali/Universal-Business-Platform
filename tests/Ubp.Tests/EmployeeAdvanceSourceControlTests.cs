using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// صلاحية التحكم في حقول إضافة السلفة (0280): مصدر الصرف + تاريخ المستند + عدد الأقساط.
/// بلا الصلاحية: المصدر خزينة الفرع فقط، والتاريخ يوم التسجيل، والأقساط 1 —
/// والحقول الثلاثة مسجلة كصلاحية قابلة للمنح على شاشتي المصروفات والسلف.
/// </summary>
public sealed class EmployeeAdvanceSourceControlTests
{
    [Fact]
    public void Without_permission_the_fields_are_forced_to_defaults()
    {
        var input = new EmployeeAdvanceInput
        {
            TreasuryId = Guid.CreateVersion7(),
            CreditAccountId = Guid.CreateVersion7(),
            DocDate = new DateTime(2020, 1, 1),
            RequestedInstallments = 5
        };

        EmployeeAdvanceService.NormalizeControlledFields(input, canControl: false);

        Assert.Null(input.CreditAccountId);
        Assert.Equal(DateTime.Today, input.DocDate);
        Assert.Equal(1, input.RequestedInstallments);
    }

    [Fact]
    public void Without_permission_a_treasury_is_required()
    {
        // بلا صلاحية لا يُقبل «مصدر حساب» — تظهر الخزائن فقط للاختيار منها.
        var input = new EmployeeAdvanceInput { CreditAccountId = Guid.CreateVersion7() };
        var ex = Assert.Throws<ValidationAppException>(() =>
            EmployeeAdvanceService.NormalizeControlledFields(input, canControl: false));
        Assert.Equal("validation.required_fields", ex.Code);
    }

    [Fact]
    public void With_permission_the_requested_values_are_kept()
    {
        var date = new DateTime(2024, 5, 1);
        var accountId = Guid.CreateVersion7();
        var input = new EmployeeAdvanceInput
        {
            TreasuryId = Guid.CreateVersion7(), CreditAccountId = accountId,
            DocDate = date, RequestedInstallments = 4
        };

        EmployeeAdvanceService.NormalizeControlledFields(input, canControl: true);

        Assert.Equal(accountId, input.CreditAccountId);
        Assert.Equal(date, input.DocDate);
        Assert.Equal(4, input.RequestedInstallments);
    }

    [Fact]
    public void Source_control_action_is_registered_on_both_screens()
    {
        Assert.Contains(AppRegistry.ByCode[ScreenCodes.OperatingExpenses].Actions,
            a => a.Code == ActionCodes.AdvanceSourceControl);
        Assert.Contains(AppRegistry.ByCode[ScreenCodes.PayrollLoans].Actions,
            a => a.Code == ActionCodes.AdvanceSourceControl);
    }
}
