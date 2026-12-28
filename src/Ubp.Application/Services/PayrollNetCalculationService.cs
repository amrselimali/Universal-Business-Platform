using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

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
    // معاينة عمولات التنفيذ (0287) بلا كتابة دفتر — اختياري كمنشئات الاختبارات.
    private readonly PayrollCommissionEngine? _commissions;
    // تقريب صرف الصافي (0294) — اختياري كمنشئات الاختبارات.
    private readonly PayrollValidationService? _validation;
    private readonly SeniorVisibilityGuard? _seniorGuard;

    public PayrollNetCalculationService(IPayrollFoundationRepository foundation,
        IPayrollConfigurationRepository configuration, IPayrollOperationsRepository operations,
        IPayrollStatutoryRepository statutory, IPayrollOpeningBalanceRepository openingBalances,
        IPayrollRunRepository runs,
        IEmployeeRepository employees, PayrollEmployeeCalculator calculator,
        IPayrollSimulationRepository simulations, PayrollPolicyResolver policyResolver,
        PayrollDataProviderService providers, ISettingsService settings,
        PayrollCommissionEngine? commissions = null,
        PayrollValidationService? validation = null,
        SeniorVisibilityGuard? seniorGuard = null)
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
        _commissions = commissions;
        _validation = validation;
        _seniorGuard = seniorGuard;
    }

    public async Task<PayrollSimulationResult> SimulateAsync(PayrollSimulationRequest request,
        CancellationToken ct = default, ActorContext? actor = null)
    {
        // موظف محجوب بلا صلاحية: مرفوض كغير موجود (0326)؛ بلا فاعل
        // (مسارات داخلية/تسوية نظامية) لا يُفلتر الحساب.
        if (actor is not null)
            await PayrollSeniorVisibility.EnsureNotHiddenAsync(
                _seniorGuard, _employees, actor, request.EmployeeId, ct);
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
        var adjustments = await _operations.ListAdjustmentsAsync(from, to, employee.Id, null, ct);
        // المحاكاة تعرض القسط والجزاء دون استهلاك — الإصلاح 1 (بلا payrollRunId
        // فلا تُضاف استهلاكات دورة سابقة إلى قائمة المستحق).
        var dueAdvanceInstallments = await _operations.ListDueAdvanceInstallmentsAsync(
            employee.Id, from, to, null, ct);
        var duePenalties = await _operations.ListDuePenaltiesAsync(employee.Id, from, to, null, ct);
        var dueEmployeeSessions = await _operations.ListDueEmployeeSessionsAsync(employee.Id, to, null, ct); // 0301
        var (taxPolicy, treatment, policyId, treatmentId) =
            await ResolveEmployeeTaxAsync(employee, profile, asOf, ct, to);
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
                policyId, treatmentId, profile?.NationalId, null, ct);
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
        var (commissionSettings, commissionItem, commissionActivated, commissionItemIds) =
            await ResolveCommissionAsync(items, employeeItems, ct);
        var basis = PayrollManualItems.ComputeBasis(items, employeeItems, itemPolicies,
            asOf, proration.Factor, commissionActivated ? commissionItemIds : null);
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
        {
            var approvedLeaves = await _operations.ListLeavesAsync(from, to, employee.Id, ct);
            var (approvedLeaveDates, paidLeaveDates, unpaidLeaveDates) =
                PayrollAttendancePhase1Rules.LeaveDateSets(approvedLeaves, from, to);
            // كما في الدورة تماماً (0286): مسح غياب الإجازة المدفوعة، وبلا حضور
            // طوال الفترة لا خصم شهر كامل عند تفعيل التنبيه.
            attendance = PayrollAttendancePhase1Rules.ClearPaidLeaveAbsence(
                attendance, paidLeaveDates, effectiveAttendance.PaidLeaveClearsAbsence);
            if (missingRule.Enabled)
                missingAbsenceHours = PayrollManualItems.ComputeMissingAbsenceHours(
                    from, to, hireDate, effectiveServiceEnd,
                    attendance, approvedLeaveDates, effectiveAttendance,
                    profile?.TimeManagementEnabled ?? false, missingRule, unpaidLeaveDates);
            missingAbsenceHours += PayrollManualItems.ComputeUnpaidLeaveHours(
                from, to, approvedLeaves, attendance, effectiveAttendance.HoursPerDay);
            if (PayrollNoAttendanceAlertModes.Normalize(
                    effectiveAttendance.NoAttendanceAlertMode)
                != PayrollNoAttendanceAlertModes.Off
                && PayrollAttendancePhase1Rules.HasNoAttendance(
                    attendance, approvedLeaveDates.Count > 0))
                missingAbsenceHours = 0m;
        }
        var built = PayrollInputsBuilder.BuildInputs(grossBase, insurableBase,
            to.DayNumber - from.DayNumber + 1, effectiveAttendance, basis.ActivatedItems, attendance, adjustments,
            dueAdvanceInstallments, duePenalties, missingAbsenceHours, profile?.HourlyRate, PayrollManualItems.ResolveLatenessEnabled(
                await _configuration.GetEmployeeLatenessDeductionEnabledAsync(employee.Id, asOf, ct), items, itemPolicies, asOf), await _operations.MeterUnitsTotalAsync(employee.Id, from, to, ct), dueEmployeeSessions);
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
            throw new InvalidOperationException(providerContext.BlockingProblems[0].MessageAr);
        var providerValues = await _providers.ResolveForEmployeeAsync(providerContext,
            employee.Id, employee.BranchId, from, to, ct);
        foreach (var pair in providerValues) inputs[pair.Key] = pair.Value;
        // الخلايا الثابتة المنسَّبة فوق تسويات البند، وقيمة الإضافي باسم كود بندها؛
        // وتجاوزات البنود في طلب المحاكاة تغلب الخلايا (تُطبَّق بعدها أدناه).
        foreach (var (code, cell) in basis.CellInputs)
            inputs[code] = cell + built.Values.GetValueOrDefault(code);
        // مدخل بند الإضافي = المحسوب من الحضور + تسوياته (يدوية و«ضمن
        // المرتب»)؛ بند المعادلة يقرأ OVERTIME_AMOUNT المحسوب وحده ويجمع
        // التسوية فوقه في المنسّق، واليدوي يقرأ هذا المدخل كما هو.
        inputs[PayrollInputsBuilder.OvertimeItemCode] =
            built.Values.GetValueOrDefault("OVERTIME_AMOUNT")
            + built.ItemAdjustments.GetValueOrDefault(
                PayrollInputsBuilder.OvertimeItemCode);
        await ApplyCommissionPreviewAsync(employee, commissionSettings, commissionItem,
            commissionActivated, built, inputs, from, to, items, ct);
        if (request.DeductionOverride is { } extraDeduction && extraDeduction > 0)
            inputs["DEDUCTIONS"] = inputs.GetValueOrDefault("DEDUCTIONS") + extraDeduction;
        if (request.ItemOverrides is not null)
            foreach (var pair in request.ItemOverrides) inputs[pair.Key] = pair.Value;

        // قاعدة التأمين الصحي الشامل للموظف من حالته الشاملة (أو قاعدة التاريخ كما قبل).
        var (healthRule, healthApplicable) =
            await _statutory.ResolveEmployeeHealthAsync(profile, defaultHealthRule, asOf, ct);
        var effectiveVersions = basis.ActivatedItems
            .Select(item => commissionActivated && commissionItemIds.Contains(item.Id)
                ? new PayrollItemVersion
                {
                    Id = Guid.NewGuid(), PayrollItemId = item.Id, EffectiveFrom = from,
                    CalculationType = "manual", RoundingMode = "none", IsApproved = true
                }
                : PayrollManualItems.ResolveVersion(item,
                    PayrollManualItems.EffectiveDbVersion(versions, item.Id, asOf),
                    PayrollManualItems.EffectivePolicy(itemPolicies, item.Id, asOf),
                    formulas))
            .ToList();
        var breakdown = _calculator.Calculate(new PayrollEmployeeCalculationInput
        {
            EmployeeId = employee.Id, EmployeeName = employee.NameAr, BranchId = employee.BranchId,
            CurrencyCode = currencyCode, PeriodFrom = from, PeriodTo = to, AsOfDate = asOf,
            CalculationVersion = "simulation", ContractGross = grossBase,
            ContractInsurable = null, InsurableFixedAmount = basis.InsurableFixed,
            SalarySuspended = profile?.SalarySuspended ?? false,
            InsuranceStatusCode = profile?.InsuranceStatusCode, NationalityCode = profile?.NationalityCode,
            NonWorkingWives = profile?.NonWorkingWives ?? 0, Dependents = profile?.Dependents ?? 0,
            HealthInsuranceApplicable = healthApplicable,
            SubjectToPayrollTax = appSettings.SubjectToPayrollTax,
            SubjectToSocialInsurance = appSettings.SubjectToSocialInsurance,
            SubjectToHealthInsurance = appSettings.SubjectToHealthInsurance,
            Items = basis.ActivatedItems, Versions = effectiveVersions,
            Formulas = formulas, Inputs = inputs,
            ItemAdjustments = built.ItemAdjustments,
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
            HealthRule = healthApplicable ? healthRule : null,
            NetRoundingStep = _validation is null
                ? 0m
                : (await _validation.GetOutputSettingsAsync(ct)).EffectiveNetRoundingStep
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
}
