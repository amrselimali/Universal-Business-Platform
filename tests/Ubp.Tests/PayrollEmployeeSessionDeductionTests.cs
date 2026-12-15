using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0301 — خصم جلسات الموظفين من المرتب: بند نظام تلقائي بلا تفعيل في
/// الملف، متغيره مجموع الجلسات المرحّلة غير المسوّاة حتى نهاية فترة
/// المتغيرات، واستهلاكه مسجل فلا خصم مزدوج.
/// </summary>
public sealed class PayrollEmployeeSessionDeductionTests
{
    private static DueEmployeeSessionRow Session(decimal amount) => new(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        new DateOnly(2026, 12, 10), "ES-1", "خدمة", amount);

    [Fact]
    public void The_variable_sums_due_sessions()
    {
        var built = PayrollInputsBuilder.BuildInputs(7200m, null, 30,
            new PayrollAttendanceSettings { HoursPerDay = 8m },
            Array.Empty<PayrollItem>(), Array.Empty<PayrollAttendanceDaily>(),
            Array.Empty<PayrollAdjustment>(), Array.Empty<DueAdvanceInstallmentRow>(),
            Array.Empty<DuePenaltyRow>(), dueEmployeeSessions: new[]
            {
                Session(300m), Session(450.50m)
            });

        Assert.Equal(750.50m, built.Values["EMPLOYEE_SESSION_DEDUCTION"]);
    }

    [Fact]
    public void The_variable_defaults_to_zero_without_sessions()
    {
        var built = PayrollInputsBuilder.BuildInputs(7200m, null, 30,
            new PayrollAttendanceSettings { HoursPerDay = 8m },
            Array.Empty<PayrollItem>(), Array.Empty<PayrollAttendanceDaily>(),
            Array.Empty<PayrollAdjustment>(), Array.Empty<DueAdvanceInstallmentRow>(),
            Array.Empty<DuePenaltyRow>());

        Assert.Equal(0m, built.Values["EMPLOYEE_SESSION_DEDUCTION"]);
    }

    [Fact]
    public void The_item_is_a_system_item_and_known_to_formulas()
    {
        Assert.True(PayrollSystemItemCodes.IsSystemItem("EMPLOYEE_SESSION_DEDUCTION"));
        Assert.Contains("EMPLOYEE_SESSION_DEDUCTION", PayrollFormulaService.BaseVariables);
        Assert.Contains("EMPLOYEE_SESSION_DEDUCTION", PayrollLiveDeductionItemCodes.Codes);
    }

    [Fact]
    public void System_items_are_activated_without_employee_file_activation()
    {
        var item = new PayrollItem
        {
            Id = Guid.NewGuid(), Code = "EMPLOYEE_SESSION_DEDUCTION",
            NameAr = "خصم جلسات الموظفين", CategoryCode = "deduction",
            Nature = PayrollItemNatures.Deduction, AffectsNetSalary = true
        };
        var basis = PayrollManualItems.ComputeBasis(
            new[] { item }, Array.Empty<PayrollEmployeeItem>(),
            Array.Empty<PayrollItemPolicy>(), new DateOnly(2026, 12, 31), 1m);

        Assert.Contains(item, basis.ActivatedItems);
        Assert.Equal(0m, basis.ContractGross);
    }
}
