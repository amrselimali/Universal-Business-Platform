using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed class PayrollSimulationRequest
{
    public Guid EmployeeId { get; init; }
    /// <summary>current | historical | temporary</summary>
    public string Mode { get; init; } = "current";
    public DateOnly AsOfDate { get; init; }
    public Guid? RunId { get; init; }
    public decimal? ContractGrossOverride { get; init; }
    public decimal? DeductionOverride { get; init; }
    public IReadOnlyDictionary<string, decimal>? ItemOverrides { get; init; }
    /// <summary>
    /// نهاية خدمة مفروضة للتنسيب (تستخدمها التسوية النهائية: تاريخ الإنهاء هو نهاية
    /// الخدمة الفعلية قبل أن تُثبَّت على الملف عند الاعتماد) — وإلا تاريخ نهاية الخدمة في الملف.
    /// </summary>
    public DateOnly? ServiceEndDateOverride { get; init; }
}

public sealed class PayrollSimulationDifference
{
    public string Code { get; init; } = "";
    public decimal Original { get; init; }
    public decimal Simulated { get; init; }
    public decimal Difference => Simulated - Original;
}

public sealed class PayrollSimulationResult
{
    public string Mode { get; init; } = "current";
    public PayrollCalculationBreakdown Breakdown { get; init; } = new();
    public PayrollCalculationBreakdown? Original { get; init; }
    public IReadOnlyList<PayrollSimulationDifference> Differences { get; init; } =
        Array.Empty<PayrollSimulationDifference>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

/// <summary>
/// شاشة احتساب صافي المرتب: ثلاثة أوضاع (حالي/مستقبلي، إعادة حساب تاريخي، محاكاة تعديل مؤقت)
/// تستخدم نفس محرك التشغيل ولا تكتب أي شيء — لا نتائج ولا أرصدة ولا أقساط ولا إعفاءات مستهلكة.
/// </summary>
public sealed partial class PayrollNetCalculationService
{
    private readonly IPayrollFoundationRepository _foundation;
    private readonly IPayrollConfigurationRepository _configuration;
    private readonly IPayrollOperationsRepository _operations;
    private readonly IPayrollStatutoryRepository _statutory;
    private readonly IPayrollOpeningBalanceRepository _openingBalances;
    private readonly IPayrollRunRepository _runs;
    private readonly IEmployeeRepository _employees;
    private readonly PayrollEmployeeCalculator _calculator;
    private readonly IPayrollSimulationRepository _simulations;
    private readonly PayrollPolicyResolver _policyResolver;
    private readonly PayrollDataProviderService _providers;
    // خضوع الشركة للضريبة/التأمينات/الصحة (0268).
    private readonly ISettingsService _settings;

    public PayrollNetCalculationService(IPayrollFoundationRepository foundation,
        IPayrollConfigurationRepository configuration, IPayrollOperationsRepository operations,
        IPayrollStatutoryRepository statutory, IPayrollOpeningBalanceRepository openingBalances,
        IPayrollRunRepository runs,
        IEmployeeRepository employees, PayrollEmployeeCalculator calculator,
        IPayrollSimulationRepository simulations, PayrollPolicyResolver policyResolver,
        PayrollDataProviderService providers, ISettingsService settings)
    {
        _foundation = foundation;
        _configuration = configuration;
        _operations = operations;
        _statutory = statutory;
        _openingBalances = openingBalances;
        _runs = runs;
        _employees = employees;
        _calculator = calculator;
        _simulations = simulations;
        _policyResolver = policyResolver;
        _providers = providers;
        _settings = settings;
    }

    public async Task<PayrollSimulationResult> SimulateAsync(PayrollSimulationRequest request,
        CancellationToken ct = default)
    {
        var employee = await _employees.GetAsync(request.EmployeeId, ct)
            ?? throw new KeyNotFoundException("PAYROLL_EMPLOYEE_NOT_FOUND");
        var asOf = request.AsOfDate == default ? DateOnly.FromDateTime(DateTime.UtcNow) : request.AsOfDate;

        // أساس المرتب اليدوي (0270) كما في الدورة: مجموع البنود الثابتة المفعّلة
        // يحلّ محل العقد؛ والعقد (إن وُجد) لا يقدّم إلا عملته.
        var contracts = await _foundation.ListContractsAsync(employee.Id, ct);
        var contract = contracts
            .Where(x => x.EffectiveFrom <= asOf && (x.EffectiveTo is null || x.EffectiveTo >= asOf))
            .OrderByDescending(x => x.EffectiveFrom)
            .FirstOrDefault();
        var currencyCode = contract?.CurrencyCode ?? "EGP";

        var profile = await _foundation.GetProfileAsync(employee.Id, ct);
        var items = await _configuration.ListItemsAsync(false, ct);
        var versions = new List<PayrollItemVersion>();
        foreach (var item in items) versions.AddRange(await _configuration.ListItemVersionsAsync(item.Id, ct));
        var formulas = await _configuration.ListFormulasAsync(ct);
        var itemPolicies = await _configuration.ListItemPoliciesAsync(null, ct);

        var from = new DateOnly(asOf.Year, asOf.Month, 1);
        var to = from.AddMonths(1).AddDays(-1);
        var attendance = await _operations.ListAttendanceAsync(from, to, employee.Id, ct);
        var adjustments = await _operations.ListAdjustmentsAsync(from, to, employee.Id, ct);
        // المحاكاة تعرض القسط والجزاء دون استهلاك — الإصلاح 1 (بلا payrollRunId
        // فلا تُضاف استهلاكات دورة سابقة إلى قائمة المستحق).
        var dueAdvanceInstallments = await _operations.ListDueAdvanceInstallmentsAsync(
            employee.Id, from, to, null, ct);
        var duePenalties = await _operations.ListDuePenaltiesAsync(employee.Id, from, to, null, ct);

        var (taxPolicy, treatment, policyId, treatmentId) =
            await ResolveEmployeeTaxAsync(employee, profile, asOf, ct);
        var exemptions = await _statutory.ListTaxExemptionsAsync(asOf, ct);
        var defaultHealthRule = await _statutory.GetHealthInsuranceRuleAsync(asOf, ct);
        var branchCode = employee.BranchId is { } branchId
            ? await _statutory.GetBranchCodeAsync(branchId, ct)
            : null;
        var insurancePolicy = await _statutory.GetInsurancePolicyAsync(branchCode, asOf, ct);
        // معادلة الوعاء الضريبي للسياسة الفعالة + شرائح التأمين المتدرجة — كما في الدورة.
        var taxBaseComponents = taxPolicy is null
            ? null
            : await _statutory.GetTaxBaseComponentsAsync(taxPolicy.Code, ct);
        var insuranceBrackets = insurancePolicy is null
            ? null
            : await _statutory.ListInsuranceBracketsAsync(insurancePolicy.Id, ct);

        var companyId = await _statutory.GetCompanyIdAsync(ct);
        // نطاق التراكم من إعداد السنة المحفوظ مثل الدورة تماماً (لا من فرع الموظف):
        // بدونه كانت المحاكاة تحسب بفرع الموظف دائماً فتختلف عن الدورة عند مستوى الشركة.
        var taxSettings = await _statutory.GetTaxSettingsAsync(companyId, asOf.Year.ToString("D4"), asOf, ct);
        // خضوع الشركة (0268) — كما في الدورة تماماً.
        var appSettings = await _settings.GetAsync(ct);
        var scopeType = taxSettings is not null && PayrollTaxScopes.IsValid(taxSettings.ScopeType)
            ? taxSettings.ScopeType.ToUpperInvariant()
            : (employee.BranchId is null ? PayrollTaxScopes.Company : PayrollTaxScopes.Branch);
        var taxBranchId = scopeType == PayrollTaxScopes.Branch ? employee.BranchId : null;
        var period = PayrollStatutoryRepository.PeriodKey(companyId, asOf);
        var balance = await _statutory.GetTaxBalanceAsync(employee.Id, period.TaxPeriodId,
            scopeType, taxBranchId, policyId, treatmentId, profile?.NationalId, ct);
        // سياسة نقل الرصيد بين الفروع (B4) مثل الدورة: في نطاق الفرع مع CARRY_FORWARD
        // يتبع التراكمي السنوي الموظف عبر كل الفروع ويُحمل الرصيد الدائن من الفرع السابق.
        var carryForward = string.Equals(
            taxSettings?.BranchCarryPolicy ?? PayrollTaxBranchCarryPolicies.CarryForward,
            PayrollTaxBranchCarryPolicies.CarryForward, StringComparison.OrdinalIgnoreCase);
        var carryAcrossBranches = scopeType == PayrollTaxScopes.Branch && carryForward;
        decimal taxYtdTaxable, taxYtdWithheld, taxCreditBalance;
        if (carryAcrossBranches)
        {
            var across = await _statutory.GetTaxYearToDateAcrossScopesAsync(employee.Id, period.TaxPeriodId,
                policyId, treatmentId, profile?.NationalId, ct);
            var carriedCredit = 0m;
            if (balance is null)
            {
                var otherBalances = await _statutory.ListTaxBalancesForYearAsync(employee.Id,
                    period.TaxPeriodId, policyId, treatmentId, profile?.NationalId, ct);
                carriedCredit = otherBalances
                    .Where(b => b.BranchId != taxBranchId)
                    .OrderByDescending(b => b.TaxWithheldYtd).ThenByDescending(b => b.TaxableIncomeYtd)
                    .FirstOrDefault()?.CreditBalance ?? 0m;
            }
            var opening = await _openingBalances.GetAsync(employee.Id, period.TaxYearCode, ct);
            var openingTotals = PayrollOpeningBalanceRules.ApplyToYearToDate(across.Taxable, across.Withheld, opening);
            taxYtdTaxable = openingTotals.Taxable;
            taxYtdWithheld = openingTotals.Withheld;
            taxCreditBalance = balance?.CreditBalance ?? carriedCredit;
        }
        else
        {
            taxYtdTaxable = balance?.TaxableIncomeYtd ?? 0m;
            taxYtdWithheld = balance?.TaxWithheldYtd ?? 0m;
            taxCreditBalance = balance?.CreditBalance ?? 0m;
        }

        // التنسيب في المحاكاة مثل التشغيل: التعيين داخل الشهر أو انتهاء
        // الخدمة وسطه ينسبان الراتب — وتجاوز نهاية الخدمة (من التسوية النهائية) يغلب.
        // سياسة الحضور من وردية الموظف السارية (0276): الطريقة وأيام العطلة والتنسيب.
        var shiftPolicy = await _configuration.GetEmployeeAttendancePolicyAsync(
            employee.Id, asOf, ct);
        var effectiveAttendance = PayrollManualItems.ResolveAttendanceSettings(
            shiftPolicy, items, itemPolicies, asOf);
        var hireDate = employee.HireDate is { } hire ? DateOnly.FromDateTime(hire) : (DateOnly?)null;
        var effectiveServiceEnd = request.ServiceEndDateOverride ?? profile?.ServiceEndDate;
        var proration = PayrollProration.Calculate(from, to, hireDate, effectiveServiceEnd,
            PayrollProration.ResolveMethod(effectiveAttendance.ProrationMethod),
            PayrollProration.ParseWeekendDays(effectiveAttendance.WeekendDays));
        // أيام العمل منذ بداية السنة الضريبية (30/360) لمعادلة السنوية — المادة 10.
        var daysWorkedYtd = PayrollCalculationEngines.TaxYearDaysWorked(
            new DateOnly(asOf.Year, 1, 1), hireDate, to, effectiveServiceEnd);
        var employeeItems = await _configuration.ListEmployeeItemsAsync(employee.Id, ct);
        var basis = PayrollManualItems.ComputeBasis(items, employeeItems, itemPolicies,
            asOf, proration.Factor);
        // تجاوز الإجمالي في المحاكاة يغلب مجموع الخلايا الثابتة (كما كان يغلب راتب
        // العقد)؛ وبلا تجاوز يكون الأساس مجموع الخلايا المنسَّبة.
        var grossBase = request.ContractGrossOverride is { } grossOverride
            ? decimal.Round(grossOverride * proration.Factor, 2)
            : basis.ContractGross;
        var insurableBase = basis.InsurableFixed;
        var policies = await _configuration.ListPoliciesAsync(ct);
        // قاعدة الغياب لليوم بلا صف (0271) — كما في الدورة تماماً.
        var missingRule = PayrollManualItems.ResolveMissingAbsenceRule(items, itemPolicies, asOf);
        var missingAbsenceHours = 0m;
        if (missingRule.Enabled)
        {
            var approvedLeaves = await _operations.ListLeavesAsync(from, to, employee.Id, ct);
            var approvedLeaveDates = new HashSet<DateOnly>();
            foreach (var leave in approvedLeaves.Where(l =>
                         string.Equals(l.Status, "approved", StringComparison.OrdinalIgnoreCase)))
                for (var day = leave.FromDate; day <= leave.ToDate; day = day.AddDays(1))
                    approvedLeaveDates.Add(day);
            missingAbsenceHours = PayrollManualItems.ComputeMissingAbsenceHours(
                from, to, hireDate, effectiveServiceEnd,
                attendance, approvedLeaveDates, effectiveAttendance,
                profile?.TimeManagementEnabled ?? false, missingRule);
        }
        var built = PayrollInputsBuilder.BuildInputs(grossBase, insurableBase,
            to.DayNumber - from.DayNumber + 1, effectiveAttendance, basis.ActivatedItems,
            attendance, adjustments, dueAdvanceInstallments, duePenalties, missingAbsenceHours);
        var policyInputs = PayrollPolicyInputs.Resolve(_policyResolver, policies,
            new PayrollPolicyResolutionContext
            {
                CompanyId = companyId, BranchId = employee.BranchId,
                DepartmentId = null, JobId = null,
                PayrollGroupId = profile?.PayrollGroupId, EmployeeId = employee.Id
            },
            asOf, built.Values);
        var inputs = new Dictionary<string, decimal>(built.Values, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in policyInputs) inputs[pair.Key] = pair.Value;
        // مزودو بيانات المرتبات في المحاكاة أيضاً (قراءة فقط — بلا لقطات):
        // مصدر بمزود مجهول يرفع خطأ صريحاً بدل صفر صامت.
        var providerContext = await _providers.LoadAsync(ct);
        if (providerContext.BlockingProblems.Count > 0)
            throw new InvalidOperationException(providerContext.BlockingProblems[0]);
        var providerValues = await _providers.ResolveForEmployeeAsync(providerContext,
            employee.Id, employee.BranchId, from, to, ct);
        foreach (var pair in providerValues) inputs[pair.Key] = pair.Value;
        // الخلايا الثابتة المنسَّبة فوق تسويات البند، وقيمة الإضافي باسم كود بندها؛
        // وتجاوزات البنود في طلب المحاكاة تغلب الخلايا (تُطبَّق بعدها أدناه).
        foreach (var (code, cell) in basis.CellInputs)
            inputs[code] = cell + built.Values.GetValueOrDefault(code);
        inputs[PayrollInputsBuilder.OvertimeItemCode] =
            built.Values.GetValueOrDefault("OVERTIME_AMOUNT");
        if (request.DeductionOverride is { } extraDeduction && extraDeduction > 0)
            inputs["DEDUCTIONS"] = inputs.GetValueOrDefault("DEDUCTIONS") + extraDeduction;
        if (request.ItemOverrides is not null)
            foreach (var pair in request.ItemOverrides) inputs[pair.Key] = pair.Value;

        // قاعدة التأمين الصحي الشامل للموظف من حالته الشاملة (أو قاعدة التاريخ كما قبل).
        var (healthRule, healthApplicable) =
            await _statutory.ResolveEmployeeHealthAsync(profile, defaultHealthRule, asOf, ct);
        var effectiveVersions = basis.ActivatedItems
            .Select(item => PayrollManualItems.ResolveVersion(item,
                PayrollManualItems.EffectiveDbVersion(versions, item.Id, asOf),
                PayrollManualItems.EffectivePolicy(itemPolicies, item.Id, asOf),
                formulas))
            .ToList();
        var breakdown = _calculator.Calculate(new PayrollEmployeeCalculationInput
        {
            EmployeeId = employee.Id, EmployeeName = employee.NameAr, BranchId = employee.BranchId,
            CurrencyCode = currencyCode, PeriodFrom = from, PeriodTo = to, AsOfDate = asOf,
            CalculationVersion = "simulation", ContractGross = grossBase,
            ContractInsurable = null,
            SalarySuspended = profile?.SalarySuspended ?? false,
            InsuranceStatusCode = profile?.InsuranceStatusCode, NationalityCode = profile?.NationalityCode,
            NonWorkingWives = profile?.NonWorkingWives ?? 0, Dependents = profile?.Dependents ?? 0,
            HealthInsuranceApplicable = healthApplicable,
            SubjectToPayrollTax = appSettings.SubjectToPayrollTax,
            SubjectToSocialInsurance = appSettings.SubjectToSocialInsurance,
            SubjectToHealthInsurance = appSettings.SubjectToHealthInsurance,
            Items = basis.ActivatedItems, Versions = effectiveVersions,
            Formulas = formulas, Inputs = inputs,
            NonTaxableAdjustments = built.NonTaxableAdjustments,
            NonInsurableAdjustments = built.NonInsurableAdjustments,
            TaxPolicy = taxPolicy, TaxExemptions = exemptions,
            TaxTreatment = treatment,
            TaxBaseComponents = taxBaseComponents,
            DaysWorkedYtd = daysWorkedYtd,
            TaxableIncomeYtd = taxYtdTaxable,
            TaxWithheldYtd = taxYtdWithheld,
            TaxCreditBalance = taxCreditBalance,
            InsurancePolicy = insurancePolicy, InsuranceBrackets = insuranceBrackets,
            HealthRule = healthApplicable ? healthRule : null
        });

        var notes = new List<string> { "SIMULATION_ONLY_NO_WRITE" };
        PayrollCalculationBreakdown? original = null;
        var differences = new List<PayrollSimulationDifference>();
        if (request.RunId is { } runId)
        {
            original = await LoadOriginalAsync(runId, employee.Id, ct, notes);
            if (original is not null) differences.AddRange(BuildDifferences(original, breakdown));
        }

        return new PayrollSimulationResult
        {
            Mode = request.Mode, Breakdown = breakdown, Original = original,
            Differences = differences, Notes = notes
        };
    }

    /// <summary>
    /// يحفظ السيناريو كمرجع مع المستخدم والوقت والإعدادات المستخدمة (بند 14.2) —
    /// بلا ترحيل وبلا أي تأثير على النتائج المعتمدة أو الأرصدة.
    /// </summary>
    public async Task<Guid> SaveScenarioAsync(PayrollSimulationRequest request,
        PayrollSimulationResult result, Ubp.Core.Security.ActorContext actor, CancellationToken ct = default)
    {
        var companyId = await _statutory.GetCompanyIdAsync(ct);
        var overrides = new List<PayrollSimulationOverrideInput>();
        if (request.ContractGrossOverride is { } gross)
            overrides.Add(new PayrollSimulationOverrideInput("CONTRACT_GROSS", null,
                gross.ToString("0.00"), "temporary-simulation"));
        if (request.DeductionOverride is { } deduction)
            overrides.Add(new PayrollSimulationOverrideInput("DEDUCTIONS", null,
                deduction.ToString("0.00"), "temporary-simulation"));
        if (request.ItemOverrides is not null)
            foreach (var pair in request.ItemOverrides)
                overrides.Add(new PayrollSimulationOverrideInput(pair.Key, null,
                    pair.Value.ToString("0.00"), "item-override"));

        var breakdown = result.Breakdown;
        var components = new List<PayrollSimulationResultInput>
        {
            new("GROSS", breakdown.GrossAmount), new("DEDUCTIONS", breakdown.DeductionsAmount),
            new("TAX", breakdown.TaxCurrent), new("INSURANCE", breakdown.EmployeeInsurance),
            new("HEALTH_INSURANCE", breakdown.EmployeeHealthInsurance), new("NET", breakdown.NetAmount),
            new("EMPLOYER_COST", breakdown.EmployerCost)
        };

        return await _simulations.SaveAsync(companyId, new PayrollSimulationSave
        {
            EmployeeId = request.EmployeeId,
            RunId = request.RunId,
            SimulationType = request.Mode.ToUpperInvariant() switch
            {
                "HISTORICAL" => "HISTORICAL",
                "TEMPORARY" => "TEMPORARY",
                _ => "CURRENT"
            },
            OriginalNet = result.Original?.NetAmount,
            SimulatedNet = breakdown.NetAmount,
            ChangedBy = actor.UserId,
            Overrides = overrides,
            Results = components
        }, ct);
    }

    public Task<IReadOnlyList<PayrollSimulationSummary>> ListScenariosAsync(Guid? employeeId,
        CancellationToken ct = default) => _simulations.ListAsync(employeeId, ct);
}
