using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من PayrollNegativeNetAdvanceTests — إلغاء الدورة، استثناء دورة التسوية،
/// واستثناء الصرف (تقسيم لسقف 300 سطر: نفس الاختبارات بلا تغيير).</summary>
public sealed partial class PayrollNegativeNetAdvanceTests
{
    [Fact]
    public async Task Cancelling_the_run_cancels_its_draft_advance()
    {
        var branch = await _db.CreateBranchAsync("NNA-B3", "فرع الإلغاء");
        var employeeId = await CreateEmployeeAsync("B3", branch);
        await SeedLoanItemAsync();
        await ActivateItemAsync(employeeId, "LOAN_DEDUCTION");
        await SeedAdvanceInstallmentAsync(employeeId, branch, 833.35m, new DateOnly(2026, 1, 15));
        var runId = await CreateRunAsync(branch);
        var actor = await _db.AdminActorAsync();

        await RunService().CalculateRunAsync(runId, "test-cancel", actor);
        Assert.Equal("draft", Assert.Single(await AdvancesAsync(runId)).Status);

        var run = await RunRepo().GetAsync(runId);
        var correction = await RunManagement().TransitionAsync(runId, run!.Version,
            PayrollRunStatuses.NeedsCorrection, actor: actor);
        await RunManagement().TransitionAsync(runId, correction.Version,
            PayrollRunStatuses.Cancelled, actor: actor);

        Assert.Equal("cancelled", Assert.Single(await AdvancesAsync(runId)).Status);
    }

    [Fact]
    public async Task Adjustment_run_never_creates_an_advance()
    {
        var branch = await _db.CreateBranchAsync("NNA-B4", "فرع التسوية");
        var employeeId = await CreateEmployeeAsync("B4", branch);
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync("""
                INSERT INTO payroll_adjustments
                    (id, employee_id, amount, effective_date, is_taxable, is_insurable,
                     status, reason)
                VALUES (@id, @employeeId, -400, DATE '2026-01-10', false, false,
                        'approved', 'تسوية استقطاع للاختبار')
                """, new { id = Guid.CreateVersion7(), employeeId });

        var runId = await CreateRunAsync(branch, PayrollRunTypes.Adjustment);
        await RunService().CalculateRunAsync(runId, "test-adjustment", await _db.AdminActorAsync());

        var result = Assert.Single(await ResultsAsync(runId));
        Assert.True(result.NetAmount < 0);
        // دورة التسوية استرداد من الموظف بطبيعتها — لا سلفة ولا ملاحظة صافي سالب.
        Assert.Empty(await AdvancesAsync(runId));
        Assert.Empty((await IssuesAsync(runId)).Where(x => x.Code == "PAYROLL_NET_NEGATIVE"));
    }

    [Fact]
    public async Task Negative_net_stays_negative_so_payment_target_excludes_it()
    {
        var branch = await _db.CreateBranchAsync("NNA-B5", "فرع الصرف");
        var employeeId = await CreateEmployeeAsync("B5", branch);
        await SeedLoanItemAsync();
        await ActivateItemAsync(employeeId, "LOAN_DEDUCTION");
        await SeedAdvanceInstallmentAsync(employeeId, branch, 833.35m, new DateOnly(2026, 1, 15));
        var runId = await CreateRunAsync(branch);

        await RunService().CalculateRunAsync(runId, "test-pay", await _db.AdminActorAsync());

        // الصافي يُحفظ سالباً (لا يُصفَّر بتحويله سلفة) فيبقى هدف الدفع الموجب فقط
        // — نفس شرط PayRunAsync (الصوافي > 0) فلا يُصرف للموظف شيء.
        var results = await ResultsAsync(runId);
        Assert.Single(results);
        Assert.All(results, x => Assert.True(x.NetAmount < 0));
        Assert.Equal(0m, results.Where(x => x.NetAmount > 0).Sum(x => x.NetAmount));
    }
}
