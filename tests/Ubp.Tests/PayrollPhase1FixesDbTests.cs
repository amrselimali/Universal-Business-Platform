using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 1 من حزمة استكمال دورة المرتبات — اختبارات قاعدة حقيقية (بعد كل
/// الترحيلات): (3) معاملة ضريبية معطّلة/مستقبلية السريان لا تسري؛ (5) دمج
/// صف الحضور بين البصمة والوردية؛ (6) منع إعادة حساب الملغاة وذرية استبدال
/// حركات الضريبة؛ (7) صرف متبقي التسوية النهائية بعد صرف صافي شهر الإنهاء.
/// </summary>
public sealed partial class PayrollPhase1FixesDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollPhase1FixesDbTests(TestDb db) => _db = db;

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

    private SettingsService Settings() => new(new SettingsRepository(_db.Factory),
        new AuditRepository(_db.Factory),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache), _db.Cache);

    private PayrollRunCalculationService RunService() => new(
        RunRepo(), FoundationRepo(), ConfigRepo(), OpsRepo(), StatutoryRepo(),
        new PayrollOpeningBalanceRepository(_db.Factory), EmployeeRepo(), Calculator(),
        new PayrollAllocationService(new PayrollAllocationRepository(_db.Factory)),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
        new EmployeeAdvanceRepository(_db.Factory), new PayrollPolicyResolver(),
        ProviderService(), Settings());

    private PayrollNetCalculationService NetService() => new(
        FoundationRepo(), ConfigRepo(), OpsRepo(), StatutoryRepo(),
        new PayrollOpeningBalanceRepository(_db.Factory), RunRepo(), EmployeeRepo(),
        Calculator(), new PayrollSimulationRepository(_db.Factory), new PayrollPolicyResolver(),
        ProviderService(), Settings());

    private PayrollSettlementService SettlementService() => new(
        NetService(), OpsRepo(), new PayrollSettlementRepository(_db.Factory), StatutoryRepo(),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
        RunRepo(), EmployeeRepo(), FoundationRepo(),
        new AccountingSettingsRepository(_db.Factory), new JournalRepository(_db.Factory),
        new JournalEntryRepository(_db.Factory), new JournalPostingRepository(_db.Factory),
        new EmployeeAdvanceRepository(_db.Factory),
        new PayrollPaymentPostingRepository(_db.Factory), new TreasuryRepository(_db.Factory),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache), _db.Factory,
        ConfigRepo());

    private async Task<Guid> CreateEmployeeAsync(string tag, Guid branch)
    {
        var actor = await _db.AdminActorAsync();
        var id = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
        {
            Code = "P1-" + tag, NameAr = "موظف مرحلة أولى " + tag, BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        return id;
    }

    [Fact]
    public async Task DisabledOrFutureTaxTreatmentDoesNotApply()
    {
        var branch = await _db.CreateBranchAsync("P1-T1", "فرع المعاملة الضريبية");
        var employeeId = await CreateEmployeeAsync("T1", branch);

        // بند ثابت خاضع للضريبة 10000 مفعّل للموظف.
        var itemId = Guid.CreateVersion7();
        await ConfigRepo().CreateItemAsync(new PayrollItem
        {
            Id = itemId, Code = "P1_BASIC", NameAr = "أساسي مرحلة أولى",
            CategoryCode = "earning", IsTaxable = true, AffectsNetSalary = true
        });
        await ConfigRepo().SaveEmployeeItemsAsync(employeeId, new[]
        {
            new PayrollEmployeeItem { PayrollItemId = itemId, IsActive = true, Amount = 10000m }
        }, null);

        // معاملة نسبة موحدة 10% مفعّلة، سريانها على ملف الموظف من فبراير.
        await StatutoryRepo().SaveTaxTreatmentAsync(new PayrollTaxTreatment
        {
            Id = Guid.CreateVersion7(), Code = "P1_FLAT", NameAr = "موحدة مرحلة أولى",
            CalculationMethod = PayrollTaxTreatmentMethods.Flat, FlatRate = 0.10m,
            PersonalExemptionEligible = false, IsActive = true
        });
        async Task SaveProfileAsync(DateOnly effectiveFrom) =>
            await FoundationRepo().SaveProfileAsync(employeeId, new PayrollEmployeeProfileInput
            {
                Status = PayrollEmployeeStatuses.Approved,
                TaxTreatmentCode = "P1_FLAT", TaxTreatmentEffectiveFrom = effectiveFrom
            });
        async Task<PayrollCalculationBreakdown> SimulateJanAsync() =>
            (await NetService().SimulateAsync(new PayrollSimulationRequest
            {
                EmployeeId = employeeId, Mode = "current", AsOfDate = new DateOnly(2026, 1, 31)
            })).Breakdown;

        // سريان مستقبلي: لا تسري على يناير (سياسة شركة غير موجودة ⇒ ضريبة صفر).
        await SaveProfileAsync(new DateOnly(2026, 2, 1));
        var future = await SimulateJanAsync();
        Assert.Equal(10000m, future.GrossAmount);
        Assert.Equal(0m, future.TaxCurrent);
        Assert.Null(future.TaxTreatmentCode);

        // سريان سارٍ: تسري 10% من 10000.
        await SaveProfileAsync(new DateOnly(2026, 1, 1));
        var applied = await SimulateJanAsync();
        Assert.Equal(1000m, applied.TaxCurrent);
        Assert.Equal("P1_FLAT", applied.TaxTreatmentCode);

        // تعطيل المعاملة: لا تسري رغم سريان تاريخها.
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE payroll_tax_treatments SET is_active = false WHERE code = 'P1_FLAT'");
        var disabled = await SimulateJanAsync();
        Assert.Equal(0m, disabled.TaxCurrent);
        Assert.Null(disabled.TaxTreatmentCode);
    }

    [Fact]
    public async Task AttendanceRowMergesFingerprintAndShiftFields()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("P1-A1", "فرع دمج الحضور");
        var employeeId = await CreateEmployeeAsync("A1", branch);
        var day = new DateOnly(2026, 1, 20); // ثلاثاء

        // صف قائم بنتائج وردية + وقتين يدويين.
        await OpsRepo().UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, WorkDate = day,
            WorkedHours = 8m, OvertimeHours = 2m, AbsenceHours = 1m,
            WeekendOvertimeHours = 3m, WeekendOvertimeMultiplier = 2m,
            CheckIn = new TimeOnly(9, 0), CheckOut = new TimeOnly(17, 0),
            Status = "processed"
        });

        // حدث بصمة يعيد حساب اليومية: ساعات العمل فقط تتحدث، والباقي محفوظ.
        var ingest = new AttendanceIngestService(
            new AttendanceDeviceRepository(_db.Factory), OpsRepo());
        await ingest.RecomputeDailyAsync(employeeId, day);
        var afterPunch = Assert.Single(await OpsRepo().ListAttendanceAsync(day, day, employeeId));
        Assert.Equal(0m, afterPunch.WorkedHours); // بلا أحداث مقبولة في الاختبار
        Assert.Equal(2m, afterPunch.OvertimeHours);
        Assert.Equal(1m, afterPunch.AbsenceHours);
        Assert.Equal(3m, afterPunch.WeekendOvertimeHours);
        Assert.Equal(2m, afterPunch.WeekendOvertimeMultiplier);
        Assert.Equal(new TimeOnly(9, 0), afterPunch.CheckIn);
        Assert.Equal(new TimeOnly(17, 0), afterPunch.CheckOut);
        Assert.Equal("processed", afterPunch.Status);

        // تطبيق الوردية: يحدّث الإضافي/الغياب ولا يمسح الوقتين.
        await OpsRepo().UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = afterPunch.Id, EmployeeId = employeeId, WorkDate = day,
            WorkedHours = 10m, OvertimeHours = 0m, AbsenceHours = 0m,
            CheckIn = new TimeOnly(9, 0), CheckOut = new TimeOnly(19, 0),
            Status = "raw"
        });
        var shifts = new PayrollShiftService(new PayrollShiftRepository(_db.Factory), OpsRepo(),
            new PermissionService(new PermissionRepository(_db.Factory), _db.Cache),
            new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))));
        var shiftId = await shifts.UpsertAsync(new AttendanceShift
        {
            Code = "P1-SHIFT", NameAr = "وردية مرحلة أولى",
            BranchId = branch, StartTime = "09:00", EndTime = "17:00"
        }, actor);
        await shifts.AssignAsync(new AttendanceShiftAssignment
        {
            Id = Guid.CreateVersion7(), EmployeeId = employeeId, ShiftId = shiftId,
            EffectiveFrom = new DateOnly(2026, 1, 1)
        }, actor);
        Assert.Equal(1, await shifts.ApplyAsync(employeeId, day, day, actor));
        var afterShift = Assert.Single(await OpsRepo().ListAttendanceAsync(day, day, employeeId));
        Assert.Equal(10m, afterShift.WorkedHours);
        Assert.Equal(2m, afterShift.OvertimeHours);
        Assert.Equal(new TimeOnly(9, 0), afterShift.CheckIn);
        Assert.Equal(new TimeOnly(19, 0), afterShift.CheckOut);
    }

    [Fact]
    public async Task CancelledRunCannotBeRecalculated()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("P1-R1", "فرع الدورة الملغاة");
        var runId = await RunRepo().CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Cancelled,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 3, 1), SalaryTo = new DateOnly(2026, 3, 31),
            VariablesFrom = new DateOnly(2026, 3, 1), VariablesTo = new DateOnly(2026, 3, 31)
        }, actor.UserId);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunService().CalculateRunAsync(runId, "test-p1", null, new[] { branch }));
        Assert.Equal("PAYROLL_RUN_LOCKED", error.Message);
    }

    [Fact]
    public async Task TaxTransactionsAreExcludedNotDeletedUntilReplaceSucceeds()
    {
        var branch = await _db.CreateBranchAsync("P1-X1", "فرع حركات الضريبة");
        var employeeId = await CreateEmployeeAsync("X1", branch);
        var companyId = await StatutoryRepo().GetCompanyIdAsync();
        var period = PayrollStatutoryRepository.PeriodKey(companyId, new DateOnly(2026, 1, 31));
        var actor = await _db.AdminActorAsync();
        var runId = await RunRepo().CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Calculated,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 1, 1), SalaryTo = new DateOnly(2026, 1, 31),
            VariablesFrom = new DateOnly(2026, 1, 1), VariablesTo = new DateOnly(2026, 1, 31)
        }, actor.UserId);

        await StatutoryRepo().SaveTaxBalanceAsync(new PayrollTaxBalance
        {
            CompanyId = companyId, TaxPeriodId = period.TaxPeriodId, EmployeeId = employeeId,
            ScopeType = PayrollTaxScopes.Company, TaxableIncomeYtd = 1000m,
            TaxDueYtd = 100m, TaxWithheldYtd = 100m, LastRunId = runId
        });
        await StatutoryRepo().ReplaceTaxTransactionsAsync(runId, employeeId, period.TaxPeriodId,
            PayrollTaxScopes.Company, null, 1000m, 100m, 100m, period.TaxYearCode);

        // قراءة التراكمي مع استبعاد الدورة (إعادة حساب) = صفر، والحركات باقية.
        var excluded = await StatutoryRepo().GetTaxYearToDateAsync(employeeId, period.TaxPeriodId,
            PayrollTaxScopes.Company, null, null, null, null, runId);
        Assert.Equal(0m, excluded.Taxable);
        var included = await StatutoryRepo().GetTaxYearToDateAsync(employeeId, period.TaxPeriodId,
            PayrollTaxScopes.Company, null);
        Assert.Equal(1000m, included.Taxable);
        Assert.Equal(100m, included.Withheld);

        // الاستبدال الناجح يكتب القيم الجديدة مرة واحدة بلا تضاعف.
        await StatutoryRepo().ReplaceTaxTransactionsAsync(runId, employeeId, period.TaxPeriodId,
            PayrollTaxScopes.Company, null, 2000m, 250m, 250m, period.TaxYearCode);
        var replaced = await StatutoryRepo().GetTaxYearToDateAsync(employeeId, period.TaxPeriodId,
            PayrollTaxScopes.Company, null);
        Assert.Equal(2000m, replaced.Taxable);
        Assert.Equal(250m, replaced.Withheld);
    }
}
