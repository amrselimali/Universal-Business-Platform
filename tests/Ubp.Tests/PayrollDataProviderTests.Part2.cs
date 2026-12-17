using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Migrations;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من PayrollDataProviderTests — تقسيم لسقف 300 سطر (نفس الاختبارات، بلا تغيير).</summary>
public sealed partial class PayrollDataProviderTests
{
    [Fact]
    public async Task CommissionFormulaUsesBookingProviderValueAndSnapshotsAreWritten()
    {
        var branch = await _db.CreateBranchAsync("PDP-B7", "فرع عمولة مزود");
        var employeeId = await CreateEmployeeAsync("B7", branch);
        await ApproveEmployeeAsync(employeeId, 20000m);
        var customerId = await CreateCustomerAsync("B7");
        await SeedBookingAsync(branch, customerId, employeeId, 5000m, new DateOnly(2026, 1, 5));
        await SeedBasicSalaryItemAsync("BASIC_SALARY", "BASIC_F");
        await SeedCommissionItemAsync("SALES_COMMISSION", "SALES_COMM_F");
        await ActivateEmployeeItemAsync(employeeId, "BASIC_SALARY", 20000m);
        await ActivateEmployeeItemAsync(employeeId, "SALES_COMMISSION");
        var code = await CreateSourceAsync("PDP-SRC-COMM", "bookings");
        try
        {
            var runId = await CreateRunAsync(branch);
            var summary = await RunService().CalculateRunAsync(runId, "test-providers", null,
                new[] { branch });
            Assert.Equal(1, summary.CalculatedCount);
            Assert.Equal(PayrollRunStatuses.Calculated, summary.Status);

            var results = await RunRepo().ListResultsAsync(runId);
            var result = Assert.Single(results);
            Assert.Equal(20500m, result.NetAmount);
            var details = await RunRepo().ListResultDetailsAsync(result.Id);
            Assert.Equal(500m, Assert.Single(details, d => d.ItemCode == "SALES_COMMISSION").Amount);

            var allocations = await ConfigRepo().ListSourceAllocationsAsync();
            var mine = Assert.Single(allocations, a => a.EmployeeId == employeeId);
            Assert.Equal("direct", mine.AllocationMethod);
            Assert.Equal(5000m, mine.SourceValue);
            Assert.Equal(5000m, mine.AllocatedValue);
            Assert.Null(mine.RuleVersion);

            // إعادة الحساب لا تكرر اللقطة ولا التوزيعات.
            var rerun = await RunRepo().CreateAsync(new PayrollRun
            {
                Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
                RunType = PayrollRunTypes.Regular, BranchId = branch,
                SalaryFrom = new DateOnly(2026, 1, 1), SalaryTo = new DateOnly(2026, 1, 31),
                VariablesFrom = new DateOnly(2026, 1, 1), VariablesTo = new DateOnly(2026, 1, 31)
            }, (await _db.AdminActorAsync()).UserId);
            var summary2 = await RunService().CalculateRunAsync(rerun, "test-providers", null,
                new[] { branch });
            Assert.Equal(1, summary2.CalculatedCount);
            var allocations2 = await ConfigRepo().ListSourceAllocationsAsync();
            Assert.Equal(allocations.Count + 1, allocations2.Count);
        }
        finally
        {
            await DeactivateSourceAsync(code);
            await DeactivateCommissionItemAsync("SALES_COMM_F");
            await DeactivateCommissionItemAsync("BASIC_F");
        }
    }

    [Fact]
    public async Task MatchingDirectRuleIsRecordedOnAllocations()
    {
        var branch = await _db.CreateBranchAsync("PDP-B8", "فرع قاعدة توزيع");
        var employeeId = await CreateEmployeeAsync("B8", branch);
        await ApproveEmployeeAsync(employeeId, 20000m);
        var customerId = await CreateCustomerAsync("B8");
        await SeedBookingAsync(branch, customerId, employeeId, 4000m, new DateOnly(2026, 1, 5));
        var code = await CreateSourceAsync("PDP-SRC-RULE", "bookings");
        await ConfigRepo().CreateDistributionRuleAsync(new PayrollDistributionRule
        {
            Id = Guid.NewGuid(), Code = code, NameAr = "قاعدة مصدر الاختبار",
            Method = PayrollDistributionMethods.Direct, Params = "{}", IsActive = true
        });
        try
        {
            var runId = await CreateRunAsync(branch);
            var summary = await RunService().CalculateRunAsync(runId, "test-providers", null,
                new[] { branch });
            Assert.Equal(1, summary.CalculatedCount);
            var allocations = await ConfigRepo().ListSourceAllocationsAsync();
            var mine = Assert.Single(allocations, a => a.EmployeeId == employeeId);
            Assert.Equal("direct", mine.AllocationMethod);
            Assert.Equal("v1", mine.RuleVersion);
        }
        finally
        {
            await DeactivateSourceAsync(code);
        }
    }

    [Fact]
    public async Task RunWithoutSourcesCalculatesAsBefore()
    {
        var branch = await _db.CreateBranchAsync("PDP-B9", "فرع بلا مصادر");
        var employeeId = await CreateEmployeeAsync("B9", branch);
        await ApproveEmployeeAsync(employeeId, 30000m);
        var runId = await CreateRunAsync(branch);
        var summary = await RunService().CalculateRunAsync(runId, "test-providers", null,
            new[] { branch });
        Assert.Equal(1, summary.CalculatedCount);
        Assert.Equal(PayrollRunStatuses.Calculated, summary.Status);
        var result = Assert.Single(await RunRepo().ListResultsAsync(runId));
        Assert.Equal(30000m, result.NetAmount);
    }

    [Fact]
    public async Task SimulationResolvesProviderValuesWithoutWritingSnapshots()
    {
        var branch = await _db.CreateBranchAsync("PDP-B10", "فرع محاكاة مزود");
        var employeeId = await CreateEmployeeAsync("B10", branch);
        await ApproveEmployeeAsync(employeeId, 20000m);
        var customerId = await CreateCustomerAsync("B10");
        await SeedBookingAsync(branch, customerId, employeeId, 5000m, new DateOnly(2026, 1, 15));
        await SeedBasicSalaryItemAsync("BASIC_SALARY_SIM", "BASIC_SIM_F");
        await SeedCommissionItemAsync("SALES_COMMISSION_SIM", "SALES_COMM_SIM_F");
        await ActivateEmployeeItemAsync(employeeId, "BASIC_SALARY_SIM", 20000m);
        await ActivateEmployeeItemAsync(employeeId, "SALES_COMMISSION_SIM");
        var code = await CreateSourceAsync("PDP-SRC-SIM", "bookings");
        try
        {
            var before = await ConfigRepo().ListSourceAllocationsAsync();
            var result = await NetService().SimulateAsync(new PayrollSimulationRequest
            {
                EmployeeId = employeeId, Mode = "current", AsOfDate = new DateOnly(2026, 1, 15)
            });
            var commission = Assert.Single(result.Breakdown.Lines, l => l.Code == "SALES_COMMISSION_SIM");
            Assert.Equal(500m, commission.Amount);
            var after = await ConfigRepo().ListSourceAllocationsAsync();
            Assert.Equal(before.Count, after.Count);
        }
        finally
        {
            await DeactivateSourceAsync(code);
            await DeactivateCommissionItemAsync("SALES_COMM_SIM_F");
            await DeactivateCommissionItemAsync("BASIC_SIM_F");
        }
    }
}
