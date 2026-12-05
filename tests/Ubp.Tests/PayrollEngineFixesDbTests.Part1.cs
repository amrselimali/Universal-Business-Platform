using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من PayrollEngineFixesDbTests (تقسيم لسقف 300 سطر).</summary>
public sealed partial class PayrollEngineFixesDbTests
{
    private async Task GroupPolicyBodyAsync()
    {
        await ResetAttendanceSettingsAsync();
        var branch = await _db.CreateBranchAsync("ENG-P1", "فرع اختبار السياسات");
        var groupId = await ConfigRepo().CreateGroupAsync(new PayrollGroup
        {
            Code = "ENG-G1", NameAr = "مجموعة اختبار"
        });
        var companyId = await StatutoryRepo().GetCompanyIdAsync();
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync("""
                INSERT INTO payroll_policies
                    (id, code, scope_type, scope_id, priority, effective_from, effect_type,
                     value_expression, is_approved)
                VALUES (@id, 'TEST_BONUS', 'payroll_group', @groupId, 0, @from, 'replace', '500', true),
                       (@id2, 'TEST_BONUS', 'company', @companyId, 0, @from, 'replace', '100', true)
                """, new
            {
                id = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
                groupId, companyId, from = new DateOnly(2020, 1, 1)
            });
        }

        await ConfigRepo().CreateFormulaAsync(new PayrollFormula
        {
            Code = "T_BONUS_F", NameAr = "مكافأة اختبار", Expression = "POLICY_TEST_BONUS"
        });
        var itemId = await ConfigRepo().CreateItemAsync(new PayrollItem
        {
            Code = "T_BONUS", NameAr = "مكافأة اختبار", CategoryCode = "earning",
            Nature = PayrollItemNatures.Addition, IsVariable = true,
            AffectsNetSalary = true, IsTaxable = false, IsInsurable = false
        });
        await ConfigRepo().AddItemVersionAsync(new PayrollItemVersion
        {
            PayrollItemId = itemId, EffectiveFrom = new DateOnly(2020, 1, 1),
            CalculationType = "formula", FormulaCode = "T_BONUS_F", IsApproved = true
        });

        var inGroupId = await CreateEmployeeAsync("P1G", branch, new DateTime(2025, 1, 1));
        await ApproveEmployeeAsync(inGroupId, 10000m, groupId);
        var outGroupId = await CreateEmployeeAsync("P1O", branch, new DateTime(2025, 1, 1));
        await ApproveEmployeeAsync(outGroupId, 10000m);

        var actor = await _db.AdminActorAsync();
        var runId = await RunRepo().CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 1, 1), SalaryTo = new DateOnly(2026, 1, 31),
            VariablesFrom = new DateOnly(2026, 1, 1), VariablesTo = new DateOnly(2026, 1, 31)
        }, actor.UserId);

        var summary = await RunService().CalculateRunAsync(runId, "test-0253", null, new[] { branch });
        Assert.Equal(2, summary.CalculatedCount);
        Assert.Equal(0, summary.FailedCount);

        var results = await RunRepo().ListResultsAsync(runId);
        async Task<decimal> BonusOfAsync(Guid employeeId)
        {
            var result = Assert.Single(results, r => r.EmployeeId == employeeId);
            var details = await RunRepo().ListResultDetailsAsync(result.Id);
            return Assert.Single(details, d => d.ItemCode == "T_BONUS").Amount;
        }
        Assert.Equal(500m, await BonusOfAsync(inGroupId));
        Assert.Equal(100m, await BonusOfAsync(outGroupId));
    }

    [Fact]
    public async Task FinalSettlementUsesProratedNetAndPeriodDaysDenominator()
    {
        await ResetAttendanceSettingsAsync();
        var branch = await _db.CreateBranchAsync("ENG-F1", "فرع اختبار التسوية");
        var employeeId = await CreateEmployeeAsync("F1", branch, new DateTime(2026, 1, 1));
        await ApproveEmployeeAsync(employeeId, 31000m);

        var computation = await SettlementService().CalculateAsync(
            employeeId, new DateOnly(2026, 1, 15), leaveDays: 10m);

        // صافي شهر الإنهاء الجزئي: 31000 × 15/31 = 15000؛
        // الأجر اليومي: 15000 ÷ 15 يوماً قابلة للاحتساب = 1000؛ بدل الإجازات: 10 × 1000 = 10000.
        Assert.Equal(15000m, computation.NetSalary);
        Assert.Equal(10000m, computation.LeavePayment);
        Assert.Equal(25000m, computation.TotalEntitlements);
        Assert.Equal(25000m, computation.NetSettlement);
        var leaveLine = Assert.Single(computation.Lines, x => x.Code == "LEAVE_PAYMENT");
        Assert.Contains("period_days:15", leaveLine.Explanation);
    }
}
