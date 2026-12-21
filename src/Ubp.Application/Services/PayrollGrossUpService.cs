using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>طلب Gross-up: موظف + صافٍ مستهدف + تاريخ الحساب + معاملة ضريبية بديلة اختيارية.</summary>
public sealed class PayrollGrossUpRequest
{
    public Guid EmployeeId { get; init; }
    public decimal TargetNet { get; init; }
    public DateOnly AsOfDate { get; init; }
    /// <summary>كود معاملة ضريبية بديل — فارغ يعني معاملة الموظف المسجلة على ملفه.</summary>
    public string? TaxTreatmentCodeOverride { get; init; }
}

/// <summary>نتيجة Gross-up: الحل + التفصيل الكامل عند الإجمالي المحلول + السياسة المستخدمة.</summary>
public sealed class PayrollGrossUpResult
{
    public NetToGrossSolution Solution { get; init; } = new();
    public PayrollCalculationBreakdown? Breakdown { get; init; }
    public PayrollGrossUpPolicy Policy { get; init; } = new();
    public string EmployeeName { get; init; } = "";
    public string CurrencyCode { get; init; } = "";
}

/// <summary>
/// تشغيل Gross-up لموظف واحد (قراءة فقط — لا يكتب شيئاً):
/// يحلّ السياسة المحفوظة، ثم يبحث ثنائياً عن إجمالي يُنتج الصافي المستهدف عبر
/// PayrollEmployeeCalculator (نفس محرك التشغيل والمحاكاة: ضريبة بمعاملة الموظف،
/// تأمينات اجتماعية، تأمين صحي شامل، ورصيد ضريبي متراكم حتى تاريخ الحساب).
/// افتراض موثّق: الإجمالي المجرَّب هو راتب الشهر الكامل — بلا بنود مرتب إضافية
/// وبلا تنسيب (تعيين/إنهاء وسط الشهر)، والوعاء التأميني يتبع الإجمالي
/// (ContractInsurable فارغ) مع بقاء حدّي أساس سياسة التأمينات ساريين.
/// </summary>
public sealed class PayrollGrossUpService
{
    private readonly IPayrollFoundationRepository _foundation;
    private readonly IPayrollStatutoryRepository _statutory;
    private readonly IEmployeeRepository _employees;
    private readonly PayrollEmployeeCalculator _calculator;
    private readonly PayrollCalculationEngines _engines;
    // خضوع الشركة للضريبة/التأمينات/الصحة (0268).
    private readonly ISettingsService _settings;
    private readonly SeniorVisibilityGuard? _seniorGuard;

    public PayrollGrossUpService(IPayrollFoundationRepository foundation,
        IPayrollStatutoryRepository statutory, IEmployeeRepository employees,
        PayrollEmployeeCalculator calculator, PayrollCalculationEngines engines,
        ISettingsService settings, SeniorVisibilityGuard? seniorGuard = null)
    {
        _foundation = foundation;
        _statutory = statutory;
        _employees = employees;
        _calculator = calculator;
        _engines = engines;
        _settings = settings;
        _seniorGuard = seniorGuard;
    }

    public async Task<PayrollGrossUpResult> SolveAsync(PayrollGrossUpRequest request,
        CancellationToken ct = default, ActorContext? actor = null)
    {
        // موظف محجوب بلا صلاحية: مرفوض كغير موجود (0326).
        if (actor is not null)
            await PayrollSeniorVisibility.EnsureNotHiddenAsync(
                _seniorGuard, _employees, actor, request.EmployeeId, ct);
        if (request.TargetNet <= 0)
            throw new ArgumentOutOfRangeException(nameof(request),
                "Target net must be greater than zero.");
        var policy = await _statutory.GetGrossUpPolicyAsync(ct)
            ?? throw new InvalidOperationException(
                "PAYROLL_GROSS_UP_POLICY_MISSING: define a gross-up policy first.");
        var asOf = request.AsOfDate == default
            ? DateOnly.FromDateTime(DateTime.UtcNow)
            : request.AsOfDate;

        var employee = await _employees.GetAsync(request.EmployeeId, ct)
            ?? throw new KeyNotFoundException("PAYROLL_EMPLOYEE_NOT_FOUND");
        // عقد الموظف **اختياري** ولا يمنع الحساب: يُستخدم لعملة الموظف فقط إن وُجد،
        // وإلا عملة الشركة الافتراضية — الاعتماد على بيانات شاشة الموظف (موجود وفعّال).
        var contract = (await _foundation.ListContractsAsync(employee.Id, ct))
            .Where(x => x.EffectiveFrom <= asOf && (x.EffectiveTo is null || x.EffectiveTo >= asOf))
            .OrderByDescending(x => x.EffectiveFrom)
            .FirstOrDefault();
        var currencyCode = string.IsNullOrWhiteSpace(contract?.CurrencyCode)
            ? "EGP"
            : contract!.CurrencyCode!;

        var profile = await _foundation.GetProfileAsync(employee.Id, ct);
        var (taxPolicy, treatment, policyId, treatmentId) = await ResolveEmployeeTaxAsync(
            employee, profile, request.TaxTreatmentCodeOverride, asOf, ct);
        // معادلة الوعاء الضريبي للسياسة الفعالة — كما في الدورة والمحاكاة؛
        // قائمة فارغة تعني السياسة بلا معادلة فيُرفض الحساب باسمها (بلا وقوع صامت
        // على تركيبة الإعفاءات القديمة)، وبنفس رسالة مسار الدورة.
        var taxBaseComponents = taxPolicy is null
            ? null
            : await _statutory.GetTaxBaseComponentsAsync(taxPolicy.Code, ct);
        // خضوع الشركة (0268): بلا خضوع للضريبة لا حاجة لمعادلة وعاء أصلاً.
        var appSettings = await _settings.GetAsync(ct);
        if (appSettings.SubjectToPayrollTax && taxPolicy is not null && taxBaseComponents?.Count == 0)
            throw new InvalidOperationException(
                $"PAYROLL_TAX_BASE_FORMULA_MISSING: tax policy '{taxPolicy.Code}' has no tax base " +
                "formula rows. Define the base formula for the policy before calculating tax.");
        // أيام العمل منذ بداية السنة الضريبية (30/360) لمعادلة السنوية — كما في
        // الدورة؛ وبلا تاريخ تعيين/انتهاء خدمة يُترك صفراً فيشتقها المحرك من الفترة.
        var hireDate = employee.HireDate is { } hire ? DateOnly.FromDateTime(hire) : (DateOnly?)null;
        var daysWorkedYtd = hireDate is null && profile?.ServiceEndDate is null
            ? 0
            : PayrollCalculationEngines.TaxYearDaysWorked(
                new DateOnly(asOf.Year, 1, 1), hireDate, asOf, profile?.ServiceEndDate);
        var exemptions = await _statutory.ListTaxExemptionsAsync(asOf, ct);
        var defaultHealthRule = await _statutory.GetHealthInsuranceRuleAsync(asOf, ct);
        var branchCode = employee.BranchId is { } branchId
            ? await _statutory.GetBranchCodeAsync(branchId, ct)
            : null;
        var insurancePolicy = await _statutory.GetInsurancePolicyAsync(branchCode, asOf, ct);
        var (healthRule, healthApplicable) =
            await _statutory.ResolveEmployeeHealthAsync(profile, defaultHealthRule, asOf, ct);

        var companyId = await _statutory.GetCompanyIdAsync(ct);
        // نطاق التراكم من إعداد السنة المحفوظ مثل الدورة والمحاكاة تماماً —
        // اشتقاقه من فرع الموظف كان يقرأ رصيداً بنطاق خاطئ فيفقد التراكمي
        // (رصيد COMPANY لا يُقرأ بنطاق BRANCH) فيحسب الـ gross-up بلا YTD.
        var taxSettings = await _statutory.GetTaxSettingsAsync(companyId, asOf.Year.ToString("D4"), asOf, ct);
        var scopeType = taxSettings is not null && PayrollTaxScopes.IsValid(taxSettings.ScopeType)
            ? taxSettings.ScopeType.ToUpperInvariant()
            : (employee.BranchId is null ? PayrollTaxScopes.Company : PayrollTaxScopes.Branch);
        var taxBranchId = scopeType == PayrollTaxScopes.Branch ? employee.BranchId : null;
        var period = PayrollStatutoryRepository.PeriodKey(companyId, asOf);
        var balance = await _statutory.GetTaxBalanceAsync(employee.Id, period.TaxPeriodId,
            scopeType, taxBranchId, policyId, treatmentId, profile?.NationalId, ct);

        var from = new DateOnly(asOf.Year, asOf.Month, 1);
        var to = from.AddMonths(1).AddDays(-1);
        PayrollCalculationBreakdown CalculateAt(decimal gross) => _calculator.Calculate(
            new PayrollEmployeeCalculationInput
            {
                EmployeeId = employee.Id, EmployeeName = employee.NameAr,
                BranchId = employee.BranchId, CurrencyCode = currencyCode,
                PeriodFrom = from, PeriodTo = to, AsOfDate = asOf,
                CalculationVersion = "gross-up", ContractGross = gross,
                // الوعاء التأميني يتبع الإجمالي المجرَّب (بلا عقد تأميني منفصل هنا).
                ContractInsurable = null,
                SalarySuspended = profile?.SalarySuspended ?? false,
                InsuranceStatusCode = profile?.InsuranceStatusCode,
                NationalityCode = profile?.NationalityCode,
                NonWorkingWives = profile?.NonWorkingWives ?? 0,
                Dependents = profile?.Dependents ?? 0,
                HealthInsuranceApplicable = healthApplicable,
                TaxPolicy = taxPolicy, TaxExemptions = exemptions, TaxTreatment = treatment,
                TaxBaseComponents = taxBaseComponents,
                SubjectToPayrollTax = appSettings.SubjectToPayrollTax,
                SubjectToSocialInsurance = appSettings.SubjectToSocialInsurance,
                SubjectToHealthInsurance = appSettings.SubjectToHealthInsurance,
                DaysWorkedYtd = daysWorkedYtd,
                TaxableIncomeYtd = balance?.TaxableIncomeYtd ?? 0m,
                TaxWithheldYtd = balance?.TaxWithheldYtd ?? 0m,
                TaxCreditBalance = balance?.CreditBalance ?? 0m,
                InsurancePolicy = insurancePolicy,
                HealthRule = healthApplicable ? healthRule : null
            });

        var solution = _engines.SolveNetToGrossWithPolicy(
            request.TargetNet, 0m, gross => CalculateAt(gross).NetAmount, policy);

        return new PayrollGrossUpResult
        {
            Solution = solution, Policy = policy,
            EmployeeName = employee.NameAr, CurrencyCode = currencyCode,
            Breakdown = solution.Converged ? CalculateAt(solution.Gross) : null
        };
    }

    /// <summary>
    /// حلّ ضريبة موظف واحد من معاملته — نفس قواعد الدورة في
    /// PayrollNetCalculationService.ResolveEmployeeTaxAsync: كود معاملة غير موجود
    /// أو سياسة معاملة مفقودة ← رفض صريح باسم الموظف؛ كود فارغ ← سياسة الشركة السارية.
    /// </summary>
    private async Task<(PayrollTaxPolicy? Policy, PayrollTaxTreatment? Treatment,
        Guid? PolicyId, Guid? TreatmentId)> ResolveEmployeeTaxAsync(Employee employee,
        PayrollEmployeeProfile? profile, string? overrideCode, DateOnly asOf,
        CancellationToken ct)
    {
        var code = (overrideCode ?? profile?.TaxTreatmentCode)?.Trim();
        if (string.IsNullOrWhiteSpace(code))
            return (await _statutory.GetTaxPolicyAsync(asOf, ct), null, null, null);
        var treatment = await _statutory.GetTaxTreatmentAsync(code, ct)
            ?? throw new InvalidOperationException(
                $"PAYROLL_TAX_TREATMENT_NOT_FOUND: employee {employee.NameAr} ({employee.Code}) " +
                $"has unknown tax treatment '{code}'.");
        // المرحلة 1 (كما في الدورة): معاملة معطّلة لا تسري، ومعاملة الملف
        // لا تسري قبل تاريخ سريانها (نهاية شهر الحساب حدّاً)؛ كود بديل صريح
        // من الشاشة اختيار تجريبي فلا يحجبه تاريخ سريان معاملة الملف.
        var monthEnd = new DateOnly(asOf.Year, asOf.Month, 1).AddMonths(1).AddDays(-1);
        if (!treatment.IsActive ||
            (string.IsNullOrWhiteSpace(overrideCode) &&
             profile?.TaxTreatmentEffectiveFrom is { } effectiveFrom && effectiveFrom > monthEnd))
            return (await _statutory.GetTaxPolicyAsync(asOf, ct), null, null, null);
        if (treatment.CalculationMethod == PayrollTaxTreatmentMethods.Brackets)
        {
            var policy = await _statutory.GetTaxPolicyByCodeAsync(
                    treatment.TaxPolicyCode!.Trim(), asOf, ct)
                ?? throw new InvalidOperationException(
                    $"PAYROLL_TAX_POLICY_NOT_FOUND: employee {employee.NameAr} ({employee.Code}) " +
                    $"treatment '{code}' points to missing tax policy '{treatment.TaxPolicyCode}'.");
            return (policy, treatment, policy.Id, treatment.Id);
        }
        return (null, treatment, null, treatment.Id);
    }
}
