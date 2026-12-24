using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

public sealed partial class PayrollNegativeNetAdvanceTests
{
    [Fact]
    public async Task Skipped_on_recalculation_deletes_stale_result_and_cancels_advance()
    {
        var branch = await _db.CreateBranchAsync("NNA-B9", "فرع نتيجة المتخطى");
        var employeeId = await CreateEmployeeAsync("B9", branch);
        await SeedLoanItemAsync();
        await ActivateItemAsync(employeeId, "LOAN_DEDUCTION");
        await SeedAdvanceInstallmentAsync(employeeId, branch, 610m, new DateOnly(2026, 1, 15));
        var runId = await CreateRunAsync(branch);

        await RunService().CalculateRunAsync(runId, "test-1", await _db.AdminActorAsync());
        Assert.Equal(-610m, Assert.Single(await ResultsAsync(runId)).NetAmount);
        Assert.Equal("draft", Assert.Single(await AdvancesAsync(runId)).Status);

        // الملف لم يعد معتمداً: إعادة الحساب تتخطاه فتُحذف نتيجته القديمة
        // من الكشف والإجماليات وتُلغى سلفة الصافي السالب المسودة.
        await FoundationRepo().SaveProfileAsync(employeeId, new PayrollEmployeeProfileInput
        {
            Status = PayrollEmployeeStatuses.Draft
        });
        var summary = await RunService().CalculateRunAsync(runId, "test-2",
            await _db.AdminActorAsync());

        Assert.Equal(0, summary.CalculatedCount);
        Assert.True(summary.SkippedCount >= 1);
        Assert.Empty(await ResultsAsync(runId));
        Assert.Equal(0m, (await RunRepo().GetTotalsAsync(runId)).NetAmount);
        Assert.Equal("cancelled", Assert.Single(await AdvancesAsync(runId)).Status);
    }
}
