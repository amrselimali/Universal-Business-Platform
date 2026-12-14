using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إعادة حساب دورة المرتبات من شاشتي الدورات والمراجعة: المحسوبة وقيد
/// المراجعة تُعاد حسابهما خادمياً وتستبدل النتائج، والمعتمدة مقفولة.
/// </summary>
public sealed class PayrollRecalculateDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollRecalculateDbTests(TestDb db) => _db = db;

    private PayrollRunRepository RunRepo() => new(_db.Factory);

    private PayrollRunCalculationService RunService()
    {
        var config = new PayrollConfigurationRepository(_db.Factory);
        var calculator = new PayrollEmployeeCalculator(
            new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(),
                new PayrollFormulaService()),
            new PayrollCalculationEngines(), new PayrollExpressionEvaluator());
        var providers = new PayrollDataProviderService(
            new IPayrollDataProvider[]
            {
                new BookingsPayrollDataProvider(_db.Factory),
                new BookingLinesPayrollDataProvider(_db.Factory),
                new ExecutionPayrollDataProvider(_db.Factory),
                new MeterAdjustmentPayrollDataProvider(_db.Factory)
            }, config);
        var settings = new SettingsService(new SettingsRepository(_db.Factory),
            new AuditRepository(_db.Factory),
            new PermissionService(new PermissionRepository(_db.Factory), _db.Cache), _db.Cache);
        return new PayrollRunCalculationService(
            RunRepo(), new PayrollFoundationRepository(_db.Factory), config,
            new PayrollOperationsRepository(_db.Factory),
            new PayrollStatutoryRepository(_db.Factory),
            new PayrollOpeningBalanceRepository(_db.Factory),
            new EmployeeRepository(_db.Factory), calculator,
            new PayrollAllocationService(new PayrollAllocationRepository(_db.Factory)),
            new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
            new EmployeeAdvanceRepository(_db.Factory), new PayrollPolicyResolver(),
            providers, settings);
    }

    private async Task<Guid> CreateRunAsync(Guid branch, string status)
    {
        var actor = await _db.AdminActorAsync();
        return await RunRepo().CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = status,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 12, 1), SalaryTo = new DateOnly(2026, 12, 31),
            VariablesFrom = new DateOnly(2026, 11, 24), VariablesTo = new DateOnly(2026, 12, 23)
        }, actor.UserId);
    }

    private async Task SetStatusAsync(Guid runId, string status)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(
            "UPDATE payroll_runs SET status = @status WHERE id = @runId",
            new { runId, status });
    }

    [Fact]
    public async Task CalculatedAndUnderReviewRunsCanBeRecalculated()
    {
        var branch = await _db.CreateBranchAsync("RC-1", "فرع إعادة الحساب");
        var runId = await CreateRunAsync(branch, PayrollRunStatuses.Calculated);

        var first = await RunService().CalculateRunAsync(runId, "test-recalc-1", null,
            new[] { branch });
        Assert.Equal(PayrollRunStatuses.Calculated, first.Status);

        await SetStatusAsync(runId, PayrollRunStatuses.UnderReview);
        var second = await RunService().CalculateRunAsync(runId, "test-recalc-2", null,
            new[] { branch });
        Assert.Equal(PayrollRunStatuses.Calculated, second.Status);
        Assert.Equal(PayrollRunStatuses.Calculated, (await RunRepo().GetAsync(runId))!.Status);
    }

    [Fact]
    public async Task ApprovedRunCannotBeRecalculated()
    {
        var branch = await _db.CreateBranchAsync("RC-2", "فرع الدورة المعتمدة");
        var runId = await CreateRunAsync(branch, PayrollRunStatuses.Approved);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunService().CalculateRunAsync(runId, "test-recalc", null, new[] { branch }));
        Assert.Equal("PAYROLL_RUN_LOCKED", error.Message);
    }
}
