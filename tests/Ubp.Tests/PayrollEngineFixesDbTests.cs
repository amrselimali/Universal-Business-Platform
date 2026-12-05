using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

public sealed partial class PayrollEngineFixesDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollEngineFixesDbTests(TestDb db) => _db = db;

    private PayrollConfigurationRepository ConfigRepo() => new(_db.Factory);
    private PayrollFoundationRepository FoundationRepo() => new(_db.Factory);
    private EmployeeRepository EmployeeRepo() => new(_db.Factory);
    private PayrollRunRepository RunRepo() => new(_db.Factory);
    private PayrollOperationsRepository OpsRepo() => new(_db.Factory);
    private PayrollStatutoryRepository StatutoryRepo() => new(_db.Factory);

    private static PayrollEmployeeCalculator Calculator() => new(
        new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(), new PayrollFormulaService()),
        new PayrollCalculationEngines(), new PayrollExpressionEvaluator());

    private PayrollDataProviderService ProviderService() => new(
        new IPayrollDataProvider[]
        {
            new BookingsPayrollDataProvider(_db.Factory),
            new BookingLinesPayrollDataProvider(_db.Factory),
            new ExecutionPayrollDataProvider(_db.Factory),
            new MeterAdjustmentPayrollDataProvider(_db.Factory)
        },
        ConfigRepo());

    private PayrollRunCalculationService RunService() => new(
        RunRepo(), FoundationRepo(), ConfigRepo(), OpsRepo(), StatutoryRepo(),
        new PayrollOpeningBalanceRepository(_db.Factory), EmployeeRepo(), Calculator(),
        new PayrollAllocationService(new PayrollAllocationRepository(_db.Factory)),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
        new EmployeeAdvanceRepository(_db.Factory), new PayrollPolicyResolver(),
        ProviderService());

    private PayrollNetCalculationService NetService() => new(
        FoundationRepo(), ConfigRepo(), OpsRepo(), StatutoryRepo(), RunRepo(), EmployeeRepo(),
        Calculator(), new PayrollSimulationRepository(_db.Factory), new PayrollPolicyResolver(),
        ProviderService());

    private PayrollSettlementService SettlementService() => new(
        NetService(), OpsRepo(), new PayrollSettlementRepository(_db.Factory), StatutoryRepo(),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
        RunRepo(), EmployeeRepo(), FoundationRepo(),
        new AccountingSettingsRepository(_db.Factory), new JournalRepository(_db.Factory),
        new JournalEntryRepository(_db.Factory), new JournalPostingRepository(_db.Factory),
        new EmployeeAdvanceRepository(_db.Factory),
        new PayrollPaymentPostingRepository(_db.Factory), new TreasuryRepository(_db.Factory),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache), _db.Factory);

    private async Task<Guid> CreateEmployeeAsync(string tag, Guid branch, DateTime? hireDate, bool active = true)
    {
        var actor = await _db.AdminActorAsync();
        var id = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
        {
            Code = "ENG-" + tag, NameAr = "موظف اختبار " + tag, BranchId = branch,
            HireDate = hireDate, IsActive = active
        }, actor.UserId);
        return id;
    }

    private async Task ApproveEmployeeAsync(Guid employeeId, decimal gross, Guid? groupId = null)
    {
        var actor = await _db.AdminActorAsync();
        await FoundationRepo().SaveProfileAsync(employeeId, new PayrollEmployeeProfileInput
        {
            Status = PayrollEmployeeStatuses.Approved, PayrollGroupId = groupId
        });
        await FoundationRepo().AddContractAsync(new PayrollEmployeeContract
        {
            Id = Guid.CreateVersion7(), EmployeeId = employeeId,
            EffectiveFrom = new DateOnly(2025, 1, 1), CurrencyCode = "EGP",
            GrossSalary = gross, InsurableSalary = gross, IsApproved = true
        }, actor.UserId);
    }

    private async Task ResetAttendanceSettingsAsync()
    {
        var actor = await _db.AdminActorAsync();
        await ConfigRepo().SaveAttendanceSettingsAsync(
            PayrollAttendanceSettings.Defaults(), actor.UserId);
    }

    [Fact]
    public async Task AttendanceSettingsSeededAndRoundTripsWithValidation()
    {
        var actor = await _db.AdminActorAsync();
        var repo = ConfigRepo();
        var defaults = await repo.GetAttendanceSettingsAsync();
        Assert.True(defaults.AbsenceDeductionEnabled);
        Assert.Equal("gross", defaults.AbsenceBasis);
        Assert.Equal(8m, defaults.HoursPerDay);
        Assert.Equal(1m, defaults.OvertimeMultiplier);

        var saved = await repo.SaveAttendanceSettingsAsync(new PayrollAttendanceSettings
        {
            AbsenceDeductionEnabled = false, AbsenceBasis = "insurable",
            HoursPerDay = 7.5m, OvertimeMultiplier = 1.5m
        }, actor.UserId);
        Assert.False(saved.AbsenceDeductionEnabled);
        Assert.Equal("insurable", saved.AbsenceBasis);
        Assert.Equal(7.5m, saved.HoursPerDay);
        Assert.Equal(1.5m, saved.OvertimeMultiplier);

        var reloaded = await repo.GetAttendanceSettingsAsync();
        Assert.Equal(7.5m, reloaded.HoursPerDay);

        await Assert.ThrowsAsync<ValidationAppException>(() =>
            repo.SaveAttendanceSettingsAsync(
                new PayrollAttendanceSettings { HoursPerDay = 0 }, actor.UserId));
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            repo.SaveAttendanceSettingsAsync(
                new PayrollAttendanceSettings { OvertimeMultiplier = -1 }, actor.UserId));
    }

    [Fact]
    public async Task SeededAbsenceAndOvertimeItemsExistWithFormulas()
    {
        var items = await ConfigRepo().ListItemsAsync(false);
        Assert.Contains(items, x => x.Code == "ABSENCE_DEDUCTION" && x.CategoryCode == "deduction");
        Assert.Contains(items, x => x.Code == "OVERTIME" && x.CategoryCode == "earning");
        var formulas = await ConfigRepo().ListFormulasAsync();
        Assert.Contains(formulas, x => x.Code == "ABSENCE_DEDUCTION_F" && x.Expression == "ABSENCE_DEDUCTION");
        Assert.Contains(formulas, x => x.Code == "OVERTIME_F" && x.Expression == "OVERTIME_AMOUNT");
    }

    [Fact]
    public async Task TerminatedEmployeeIsRecordedAsSkippedWithTerminatedReason()
    {
        await ResetAttendanceSettingsAsync();
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("ENG-R1", "فرع اختبار الدورة");
        var activeId = await CreateEmployeeAsync("R1A", branch, new DateTime(2025, 1, 1));
        await ApproveEmployeeAsync(activeId, 30000m);
        var terminatedId = await CreateEmployeeAsync("R1T", branch, new DateTime(2025, 1, 1));
        await FoundationRepo().SaveProfileAsync(terminatedId, new PayrollEmployeeProfileInput
        {
            Status = PayrollEmployeeStatuses.Terminated, ServiceEndDate = new DateOnly(2025, 12, 31)
        });
        await _db.EmployeeRepo.SetActiveAsync(terminatedId, false, actor.UserId);
        // غير نشط لغير إنهاء خدمة يبقى خارج المرشحين.
        var inactiveId = await CreateEmployeeAsync("R1I", branch, new DateTime(2025, 1, 1), active: false);
        await FoundationRepo().SaveProfileAsync(inactiveId, new PayrollEmployeeProfileInput
        {
            Status = PayrollEmployeeStatuses.Approved
        });

        var candidates = await EmployeeRepo().ListRunCandidatesAsync(new[] { branch }, false);
        Assert.Contains(candidates, e => e.Id == activeId);
        Assert.Contains(candidates, e => e.Id == terminatedId);
        Assert.DoesNotContain(candidates, e => e.Id == inactiveId);
        var actives = await EmployeeRepo().ListActiveOptionsAsync(new[] { branch }, false);
        Assert.DoesNotContain(actives, e => e.Id == terminatedId);

        var runId = await RunRepo().CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 1, 1), SalaryTo = new DateOnly(2026, 1, 31),
            VariablesFrom = new DateOnly(2026, 1, 1), VariablesTo = new DateOnly(2026, 1, 31)
        }, actor.UserId);

        var summary = await RunService().CalculateRunAsync(runId, "test-0253", null, new[] { branch });
        Assert.Equal(1, summary.CalculatedCount);
        Assert.Equal(1, summary.SkippedCount);
        Assert.Equal(0, summary.FailedCount);

        var states = await RunRepo().ListRunEmployeesAsync(runId);
        var skipped = Assert.Single(states, s => s.EmployeeId == terminatedId);
        Assert.Equal(PayrollRunEmployeeStatuses.Skipped, skipped.CalculationStatus);
        Assert.Equal("PAYROLL_EMPLOYEE_TERMINATED", skipped.ErrorCode);
        var calculated = Assert.Single(states, s => s.EmployeeId == activeId);
        Assert.Equal(PayrollRunEmployeeStatuses.Calculated, calculated.CalculationStatus);

        var results = await RunRepo().ListResultsAsync(runId);
        var result = Assert.Single(results);
        Assert.Equal(30000m, result.GrossAmount);
        Assert.Equal(30000m, result.NetAmount);
    }

    [Fact]
    public async Task SimulationAppliesProrationAndAbsenceRuleLikeTheRun()
    {
        await ResetAttendanceSettingsAsync();
        // نسخ البنود المزروعة فعّالة من CURRENT_DATE (نمط 0239/0240)؛ فترة
        // الاختبار يناير 2026 أقدم من ذلك، فنرجع تاريخ السريان في إعداد
        // الاختبار فقط (UPDATE لا DELETE) حتى تُحتسب البنود في الفترة.
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync("""
                UPDATE payroll_item_versions SET effective_from = DATE '2020-01-01'
                WHERE payroll_item_id IN (
                    SELECT id FROM payroll_items
                    WHERE code IN ('ABSENCE_DEDUCTION', 'OVERTIME'))
                """);
        }
        var branch = await _db.CreateBranchAsync("ENG-S1", "فرع اختبار المحاكاة");
        var employeeId = await CreateEmployeeAsync("S1", branch, new DateTime(2026, 1, 16));
        await ApproveEmployeeAsync(employeeId, 31000m);
        await OpsRepo().UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, WorkDate = new DateOnly(2026, 1, 20),
            WorkedHours = 0, OvertimeHours = 0, AbsenceHours = 8, Status = "processed"
        });

        var result = await NetService().SimulateAsync(new PayrollSimulationRequest
        {
            EmployeeId = employeeId, Mode = "current", AsOfDate = new DateOnly(2026, 1, 31)
        });

        // الراتب المنسَّب: 31000 × 16/31 = 16000؛ خصم الغياب: 8 × (16000 ÷ 31 ÷ 8) = 516.13.
        Assert.Equal(16000m, result.Breakdown.GrossAmount);
        var absence = Assert.Single(result.Breakdown.Lines, x => x.Code == "ABSENCE_DEDUCTION");
        Assert.Equal(516.13m, absence.Amount);
        Assert.Equal(15483.87m, result.Breakdown.NetAmount);
    }

    [Fact]
    public async Task GroupPolicyVariableReachesTheRunCalculationOnlyForItsMembers()
    {
        // البند والسياسات هنا عامة (كل الموظفين يرون البند)؛ نعطّلها في finally
        // (UPDATE لا DELETE) حتى لا تلوّث اختبارات أخرى مهما كان ترتيب التشغيل.
        try
        {
            await GroupPolicyBodyAsync();
        }
        finally
        {
            await using var connection = await _db.Factory.OpenAsync();
            await connection.ExecuteAsync(
                "UPDATE payroll_items SET is_active = false WHERE code = 'T_BONUS'");
            await connection.ExecuteAsync(
                "UPDATE payroll_formulas SET is_active = false WHERE code = 'T_BONUS_F'");
            await connection.ExecuteAsync(
                "UPDATE payroll_policies SET is_approved = false WHERE code = 'TEST_BONUS'");
        }
    }

}
