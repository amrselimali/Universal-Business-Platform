using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// هارنس بنود محرك المرتبات (أ، ج، 1، 5 — ميجريشن 0253): ترتيب المعادلات،
/// التنسيب الموحد، AffectsNetSalary، IsTaxable، خصم الغياب/الإضافي، Resolver، وسجل تخطي المنتهية خدمتهم.
/// </summary>
public sealed class PayrollEngineFixesTests
{
    private static PayrollTaxPolicy FlatTax(decimal rate) => new()
    {
        Id = Guid.NewGuid(), Code = "TEST", EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = true,
        Brackets = new[] { new PayrollTaxBracket { UpperLimit = 1000000m, Rate = rate, BracketOrder = 1 } }
    };

    private static PayrollEmployeeCalculator Calculator() => new(
        new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(), new PayrollFormulaService()),
        new PayrollCalculationEngines(), new PayrollExpressionEvaluator());

    private static PayrollCalculationOrchestrator Orchestrator() => new(
        new PayrollExpressionEvaluator(), new PayrollFormulaService());

    private static PayrollItem Item(string code, string category, bool affectsNet = true,
        bool taxable = false, bool insurable = false) => new()
    {
        Id = Guid.NewGuid(), Code = code, NameAr = code, CategoryCode = category,
        AffectsNetSalary = affectsNet, IsTaxable = taxable, IsInsurable = insurable
    };

    private static PayrollItemVersion FormulaVersion(Guid itemId, string formulaCode) => new()
    {
        PayrollItemId = itemId, EffectiveFrom = new DateOnly(2020, 1, 1),
        CalculationType = "formula", FormulaCode = formulaCode
    };

    [Fact]
    public void FormulaDependingOnLaterItemComputesCorrectly()
    {
        var aaa = Item("AAA", "earning");
        var zzz = Item("ZZZ", "earning");
        var result = Orchestrator().Calculate(new PayrollCalculationRequest
        {
            EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 31),
            Items = new[] { aaa, zzz },
            Versions = new[] { FormulaVersion(aaa.Id, "F_AAA"), FormulaVersion(zzz.Id, "F_ZZZ") },
            Formulas = new[]
            {
                new PayrollFormula { Code = "F_AAA", Expression = "ZZZ + 100" },
                new PayrollFormula { Code = "F_ZZZ", Expression = "BASE * 0.1" }
            },
            Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m }
        });

        Assert.Equal(1000m, result.Lines.First(x => x.ItemCode == "ZZZ").Amount);
        Assert.Equal(1100m, result.Lines.First(x => x.ItemCode == "AAA").Amount);
        // السطور تبقى بترتيب البنود الأصلي (بالكود) — ترتيب التقييم لا يغيّر العرض.
        Assert.Equal("AAA", result.Lines[0].ItemCode);
        Assert.Equal("ZZZ", result.Lines[1].ItemCode);
    }

    [Fact]
    public void FormulaReferencingAnotherFormulaCodeResolvesInTopologicalOrder()
    {
        var p = Item("P", "earning");
        var q = Item("Q", "earning");
        var result = Orchestrator().Calculate(new PayrollCalculationRequest
        {
            EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 31),
            Items = new[] { p, q },
            Versions = new[] { FormulaVersion(p.Id, "F_P"), FormulaVersion(q.Id, "F_Q") },
            Formulas = new[]
            {
                new PayrollFormula { Code = "F_P", Expression = "F_Q + 5" },
                new PayrollFormula { Code = "F_Q", Expression = "BASE * 0.1" }
            },
            Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m }
        });

        Assert.Equal(1000m, result.Lines.First(x => x.ItemCode == "Q").Amount);
        Assert.Equal(1005m, result.Lines.First(x => x.ItemCode == "P").Amount);
    }

    [Fact]
    public void CircularFormulaDependencyIsRejectedByValidate()
    {
        var validation = new PayrollFormulaService().Validate(new[]
        {
            new PayrollFormula { Code = "F1", Expression = "F2 + 1" },
            new PayrollFormula { Code = "F2", Expression = "F1 + 1" }
        });

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, e => e.Contains("Circular", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CircularItemDependencyIsRejectedByOrchestrator()
    {
        var a = Item("A", "earning");
        var b = Item("B", "earning");
        var error = Assert.Throws<InvalidOperationException>(() => Orchestrator().Calculate(
            new PayrollCalculationRequest
            {
                EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 31),
                Items = new[] { a, b },
                Versions = new[] { FormulaVersion(a.Id, "F_A"), FormulaVersion(b.Id, "F_B") },
                Formulas = new[]
                {
                    new PayrollFormula { Code = "F_A", Expression = "B + 1" },
                    new PayrollFormula { Code = "F_B", Expression = "A + 1" }
                },
                Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m }
            }));

        Assert.Contains("Circular payroll item dependency", error.Message);
    }

    [Fact]
    public void AffectsNetSalaryFalseItemDoesNotChangeNetButKeepsLineAndCost()
    {
        var basic = Item("BASIC", "earning", taxable: true);
        var memo = Item("MEMO", "earning", affectsNet: false, taxable: true);
        PayrollCalculationBreakdown WithMemo(bool includeMemo)
        {
            var items = includeMemo ? new[] { basic, memo } : new[] { basic };
            var versions = includeMemo
                ? new[] { FormulaVersion(basic.Id, "F_BASIC"), FormulaVersion(memo.Id, "F_MEMO") }
                : new[] { FormulaVersion(basic.Id, "F_BASIC") };
            var formulas = includeMemo
                ? new[]
                {
                    new PayrollFormula { Code = "F_BASIC", Expression = "BASE" },
                    new PayrollFormula { Code = "F_MEMO", Expression = "BASE * 0.5" }
                }
                : new[] { new PayrollFormula { Code = "F_BASIC", Expression = "BASE" } };
            return Calculator().Calculate(new PayrollEmployeeCalculationInput
            {
                EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 1),
                PeriodFrom = new DateOnly(2026, 1, 1), PeriodTo = new DateOnly(2026, 1, 31),
                ContractGross = 10000m, ContractInsurable = 10000m,
                Items = items, Versions = versions, Formulas = formulas,
                Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m },
                TaxPolicy = FlatTax(0.10m)
            });
        }

        var withMemo = WithMemo(true);
        var withoutMemo = WithMemo(false);

        Assert.Equal(10000m, withMemo.GrossAmount);
        Assert.Equal(10000m, withMemo.TaxableIncome);
        Assert.Equal(1000m, withMemo.TaxCurrent);
        Assert.Equal(withoutMemo.NetAmount, withMemo.NetAmount);
        Assert.Equal(9000m, withMemo.NetAmount);
        var memoLine = Assert.Single(withMemo.Lines, x => x.Code == "MEMO");
        Assert.Equal(5000m, memoLine.Amount);
        Assert.Equal(5000m, memoLine.CostAmount);
    }

    [Fact]
    public void TaxableDeductionDoesNotIncreaseTaxableBase()
    {
        var basic = Item("BASIC", "earning", taxable: true);
        var fine = Item("FINE", "deduction", taxable: true);
        var breakdown = Calculator().Calculate(new PayrollEmployeeCalculationInput
        {
            EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 1),
            PeriodFrom = new DateOnly(2026, 1, 1), PeriodTo = new DateOnly(2026, 1, 31),
            ContractGross = 10000m, ContractInsurable = 10000m,
            Items = new[] { basic, fine },
            Versions = new[] { FormulaVersion(basic.Id, "F_BASIC"), FormulaVersion(fine.Id, "F_FINE") },
            Formulas = new[]
            {
                new PayrollFormula { Code = "F_BASIC", Expression = "BASE" },
                new PayrollFormula { Code = "F_FINE", Expression = "1000" }
            },
            Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m },
            TaxPolicy = FlatTax(0.10m)
        });

        Assert.Equal(10000m, breakdown.TaxableIncome);
        Assert.Equal(1000m, breakdown.TaxCurrent);
        Assert.Equal(2000m, breakdown.DeductionsAmount);
        Assert.Equal(8000m, breakdown.NetAmount);
    }

    [Fact]
    public void NonTaxableAdjustmentIsExcludedFromItsItemTaxBase()
    {
        var basic = Item("BASIC", "earning", taxable: true);
        var bonus = Item("BONUS", "earning", taxable: true);
        PayrollCalculationBreakdown Run(IReadOnlyDictionary<string, decimal> nonTaxable) =>
            Calculator().Calculate(new PayrollEmployeeCalculationInput
            {
                EmployeeId = Guid.NewGuid(), CurrencyCode = "EGP", AsOfDate = new DateOnly(2026, 1, 1),
                PeriodFrom = new DateOnly(2026, 1, 1), PeriodTo = new DateOnly(2026, 1, 31),
                ContractGross = 10000m, ContractInsurable = 10000m,
                Items = new[] { basic, bonus },
                Versions = new[] { FormulaVersion(basic.Id, "F_BASIC"), FormulaVersion(bonus.Id, "F_BONUS") },
                Formulas = new[]
                {
                    new PayrollFormula { Code = "F_BASIC", Expression = "BASE" },
                    new PayrollFormula { Code = "F_BONUS", Expression = "BONUS" }
                },
                Inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m, ["BONUS"] = 500m },
                NonTaxableAdjustments = nonTaxable,
                TaxPolicy = FlatTax(0.10m)
            });

        var excluded = Run(new Dictionary<string, decimal> { ["BONUS"] = 300m });
        Assert.Equal(10200m, excluded.TaxableIncome);
        Assert.Equal(1020m, excluded.TaxCurrent);
        Assert.Equal(500m, excluded.Lines.First(x => x.Code == "BONUS").Amount);

        var included = Run(new Dictionary<string, decimal>());
        Assert.Equal(10500m, included.TaxableIncome);
        Assert.Equal(1050m, included.TaxCurrent);
    }

    private static PayrollAttendanceDaily Day(DateOnly date, decimal worked, decimal overtime, decimal absence) => new()
    {
        Id = Guid.NewGuid(), EmployeeId = Guid.NewGuid(), WorkDate = date,
        WorkedHours = worked, OvertimeHours = overtime, AbsenceHours = absence
    };

    [Fact]
    public void BuildInputsUsesProratedGrossAndDocumentedAbsenceRule()
    {
        var built = PayrollInputsBuilder.BuildInputs(30000m, 30000m, 30,
            PayrollAttendanceSettings.Defaults(), Array.Empty<PayrollItem>(),
            new[] { Day(new DateOnly(2026, 1, 5), 8m, 10m, 16m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());

        Assert.Equal(30000m, built.Values["BASE"]);
        Assert.Equal(30000m, built.Values["GROSS"]);
        Assert.Equal(30000m, built.Values["CONTRACT_GROSS"]);
        // الأجر اليومي 30000 ÷ 30 = 1000؛ الساعي 1000 ÷ 8 = 125؛ الغياب 16 × 125 = 2000.
        Assert.Equal(2000m, built.Values["ABSENCE_DEDUCTION"]);
        // الإضافي 10 × 125 × 1 = 1250.
        Assert.Equal(1250m, built.Values["OVERTIME_AMOUNT"]);
    }

    [Fact]
    public void AbsenceDeductionIsCappedAtProratedGrossAndDisabledIsZero()
    {
        var capped = PayrollInputsBuilder.BuildInputs(30000m, 30000m, 30,
            PayrollAttendanceSettings.Defaults(), Array.Empty<PayrollItem>(),
            new[] { Day(new DateOnly(2026, 1, 5), 0m, 0m, 400m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        // 400 × 125 = 50000 تُقفل عند 30000.
        Assert.Equal(30000m, capped.Values["ABSENCE_DEDUCTION"]);

        var disabled = PayrollInputsBuilder.BuildInputs(30000m, 30000m, 30,
            new PayrollAttendanceSettings { AbsenceDeductionEnabled = false },
            Array.Empty<PayrollItem>(),
            new[] { Day(new DateOnly(2026, 1, 5), 8m, 10m, 16m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        Assert.Equal(0m, disabled.Values["ABSENCE_DEDUCTION"]);
        Assert.Equal(1250m, disabled.Values["OVERTIME_AMOUNT"]);
    }

    [Fact]
    public void ManualOvertimeValueWinsOverComputed()
    {
        var overtimeItem = Item("OVERTIME", "earning");
        var adjustments = new[]
        {
            new PayrollAdjustment
            {
                Id = Guid.NewGuid(), EmployeeId = Guid.NewGuid(), PayrollItemId = overtimeItem.Id,
                Amount = 3000m, EffectiveDate = new DateOnly(2026, 1, 10)
            }
        };
        var built = PayrollInputsBuilder.BuildInputs(30000m, 30000m, 30,
            PayrollAttendanceSettings.Defaults(), new[] { overtimeItem },
            new[] { Day(new DateOnly(2026, 1, 5), 8m, 10m, 0m) },
            adjustments, Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());

        Assert.Equal(3000m, built.Values["OVERTIME_AMOUNT"]);

        var computed = PayrollInputsBuilder.BuildInputs(30000m, 30000m, 30,
            PayrollAttendanceSettings.Defaults(), new[] { overtimeItem },
            new[] { Day(new DateOnly(2026, 1, 5), 8m, 10m, 0m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        Assert.Equal(1250m, computed.Values["OVERTIME_AMOUNT"]);
    }

    [Fact]
    public void InsurableBasisIsUsedWhenConfiguredAndFallsBackToGross()
    {
        var settings = new PayrollAttendanceSettings { AbsenceBasis = PayrollAttendanceBases.Insurable };
        var built = PayrollInputsBuilder.BuildInputs(30000m, 15000m, 30, settings,
            Array.Empty<PayrollItem>(),
            new[] { Day(new DateOnly(2026, 1, 5), 0m, 0m, 16m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        // أساس تأميني 15000: اليومي 500، الساعي 62.5، الغياب 16 × 62.5 = 1000.
        Assert.Equal(1000m, built.Values["ABSENCE_DEDUCTION"]);

        var noInsurable = PayrollInputsBuilder.BuildInputs(30000m, null, 30, settings,
            Array.Empty<PayrollItem>(),
            new[] { Day(new DateOnly(2026, 1, 5), 0m, 0m, 16m) },
            Array.Empty<PayrollAdjustment>(),
            Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>());
        Assert.Equal(2000m, noInsurable.Values["ABSENCE_DEDUCTION"]);
    }

    [Fact]
    public void ResolverPrefersGroupPolicyOverCompanyPolicy()
    {
        var companyId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var policies = new[]
        {
            new PayrollPolicy
            {
                Id = Guid.NewGuid(), Code = "BONUS_RATE", ScopeType = "payroll_group", ScopeId = groupId,
                EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = true, ValueExpression = "0.05"
            },
            new PayrollPolicy
            {
                Id = Guid.NewGuid(), Code = "BONUS_RATE", ScopeType = "company", ScopeId = companyId,
                EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = true, ValueExpression = "0.02"
            },
            new PayrollPolicy
            {
                Id = Guid.NewGuid(), Code = "BONUS_RATE", ScopeType = "company", ScopeId = companyId,
                EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = false, ValueExpression = "0.99"
            }
        };
        var resolver = new PayrollPolicyResolver();
        var date = new DateOnly(2026, 1, 31);

        var inGroup = resolver.Resolve("BONUS_RATE", date,
            new PayrollPolicyResolutionContext
            {
                CompanyId = companyId, PayrollGroupId = groupId, EmployeeId = Guid.NewGuid()
            }, policies);
        Assert.Equal("0.05", inGroup!.ValueExpression);

        var outGroup = resolver.Resolve("BONUS_RATE", date,
            new PayrollPolicyResolutionContext
            {
                CompanyId = companyId, PayrollGroupId = null, EmployeeId = Guid.NewGuid()
            }, policies);
        Assert.Equal("0.02", outGroup!.ValueExpression);
    }

    [Fact]
    public void PolicyInputsExposeResolvedValuesAndIgnoreUnevaluatableOnes()
    {
        var companyId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var policies = new[]
        {
            new PayrollPolicy
            {
                Id = Guid.NewGuid(), Code = "BONUS_RATE", ScopeType = "payroll_group", ScopeId = groupId,
                EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = true, ValueExpression = "BASE * 0.1"
            },
            new PayrollPolicy
            {
                Id = Guid.NewGuid(), Code = "BROKEN", ScopeType = "company", ScopeId = companyId,
                EffectiveFrom = new DateOnly(2020, 1, 1), IsApproved = true, ValueExpression = "UNKNOWN_VAR + 1"
            }
        };
        var inputs = new Dictionary<string, decimal> { ["BASE"] = 10000m };
        var resolved = PayrollPolicyInputs.Resolve(new PayrollPolicyResolver(), policies,
            new PayrollPolicyResolutionContext
            {
                CompanyId = companyId, PayrollGroupId = groupId, EmployeeId = Guid.NewGuid()
            },
            new DateOnly(2026, 1, 31), inputs);

        Assert.Equal(1000m, resolved["POLICY_BONUS_RATE"]);
        Assert.DoesNotContain("POLICY_BROKEN", resolved.Keys);

        var none = PayrollPolicyInputs.Resolve(new PayrollPolicyResolver(),
            Array.Empty<PayrollPolicy>(),
            new PayrollPolicyResolutionContext { EmployeeId = Guid.NewGuid() },
            new DateOnly(2026, 1, 31), inputs);
        Assert.Empty(none);
    }

    [Fact]
    public void ProrationUsesCalendarPeriodDays()
    {
        var result = PayrollProration.Calculate(
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), new DateOnly(2026, 1, 16), null);

        Assert.Equal(16, result.ApplicableDays);
        Assert.Equal(31, result.PeriodDays);
        Assert.Equal(decimal.Round(16m / 31m, 6), result.Factor);
    }
}

/// <summary>تحقق على ubp_test نظيفة (TestDb يعيد بناء المخطط ويشغّل كل الميجريشنات بما فيها 0253).</summary>
public sealed class PayrollEngineFixesDbTests : IClassFixture<TestDb>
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
