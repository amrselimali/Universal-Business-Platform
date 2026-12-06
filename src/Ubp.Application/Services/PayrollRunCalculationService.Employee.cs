using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed partial class PayrollRunCalculationService
{
    /// <summary>
    /// حلّ ضريبة موظف واحد من معاملته: المعاملة ← سياستها؛ والرصيد يُربط بالسياسة
    /// والمعاملة حتى لا يُرحَّل رصيد سياسة قديمة عند تغيير السياسة.
    /// كود معاملة غير موجود أو سياسة معاملة مفقودة ← رفض صريح باسم الموظف
    /// (يتحول في الدورة إلى موظف فاشل + ملاحظة مانعة باسمه)؛ كود فارغ ← سياسة الشركة.
    /// </summary>
    private async Task<(PayrollTaxTreatment? Treatment, PayrollTaxPolicy? Policy,
        Guid? PolicyId, Guid? TreatmentId)> ResolveEmployeeTaxAsync(Employee employee,
        PayrollEmployeeProfile? profile, PayrollTaxPolicy? companyTaxPolicy, DateOnly asOf,
        CancellationToken ct)
    {
        var code = profile?.TaxTreatmentCode?.Trim();
        if (string.IsNullOrWhiteSpace(code)) return (null, companyTaxPolicy, null, null);
        var treatment = await _statutory.GetTaxTreatmentAsync(code, ct)
            ?? throw new InvalidOperationException(
                $"PAYROLL_TAX_TREATMENT_NOT_FOUND: employee {employee.NameAr} ({employee.Code}) " +
                $"has unknown tax treatment '{code}'.");
        if (treatment.CalculationMethod == PayrollTaxTreatmentMethods.Brackets)
        {
            var policy = await _statutory.GetTaxPolicyByCodeAsync(
                    treatment.TaxPolicyCode!.Trim(), asOf, ct)
                ?? throw new InvalidOperationException(
                    $"PAYROLL_TAX_POLICY_NOT_FOUND: employee {employee.NameAr} ({employee.Code}) " +
                    $"treatment '{code}' points to missing tax policy '{treatment.TaxPolicyCode}'.");
            // علم التقريب يُثريه المستودع هنا لأن قراءة السياسة بالكود لا تحمله بعد.
            policy.RoundDownTo10 = await _statutory.GetTaxPolicyRoundDownTo10Async(policy.Id, ct);
            return (treatment, policy, policy.Id, treatment.Id);
        }
        return (treatment, null, null, treatment.Id);
    }

    private async Task<string?> SkipReasonAsync(Employee employee, PayrollRun run, CancellationToken ct)
    {
        // المنتهية خدمته أولاً: ملف Terminated (ومعه IsActive=false بعد اعتماد تسوية)
        // يُسجَّل PAYROLL_EMPLOYEE_TERMINATED لا NOT_ACTIVE — البند (5).
        var profile = await _foundation.GetProfileAsync(employee.Id, ct);
        if (profile?.Status == PayrollEmployeeStatuses.Terminated) return "PAYROLL_EMPLOYEE_TERMINATED";
        if (!employee.IsActive) return "PAYROLL_EMPLOYEE_NOT_ACTIVE";
        // نطاق الدورة (البند 7): موظف فرع آخر يُستبعد ويُسجَّل في سجل التخطي —
        // والموظف بلا فرع يبقى داخل النطاق (نفس دلالة ListActiveOptionsAsync
        // حيث branch_id = NULL تعني كل الفروع). والدورات القديمة (BranchId = NULL)
        // تحتفظ بالسلوك الحالي بلا قيد.
        if (run.BranchId is { } runBranch && employee.BranchId is { } employeeBranch
            && employeeBranch != runBranch)
            return "PAYROLL_EMPLOYEE_OUT_OF_RUN_BRANCH";
        if (profile is null) return "PAYROLL_EMPLOYEE_PROFILE_MISSING";
        if (profile.Status == PayrollEmployeeStatuses.Suspended) return "PAYROLL_EMPLOYEE_SUSPENDED";
        if (profile.ServiceEndDate is { } end && end < run.SalaryFrom) return "PAYROLL_EMPLOYEE_SERVICE_ENDED";
        if (profile.Status != PayrollEmployeeStatuses.Approved) return "PAYROLL_EMPLOYEE_NOT_APPROVED";
        // نطاق المجموعة (البندان 6+7): الدورة المحددة بمجموعة تُحسب لأعضاء
        // المجموعة فقط داخل فرع الدورة — والموظف بلا مجموعة يُستبعد منها.
        if (run.GroupId is { } groupId && profile.PayrollGroupId != groupId)
            return "PAYROLL_EMPLOYEE_OUT_OF_RUN_GROUP";
        return null;
    }

    private async Task<PayrollRun> TransitionAsync(PayrollRun run, string target, CancellationToken ct)
    {
        if (!await _runs.UpdateStatusAsync(run.Id, run.Version, target, ct))
            throw new InvalidOperationException("The payroll run was changed by another user.");
        run.Status = target;
        run.Version++;
        return run;
    }

    private Task AddIssueAsync(Guid runId, string severity, string code, string message, CancellationToken ct) =>
        _runs.AddIssueAsync(new PayrollRunIssue
        {
            Id = Guid.NewGuid(), PayrollRunId = runId, Severity = severity, Code = code, Message = message
        }, ct);

    /// <summary>يحسب موظفاً واحداً ويحفظ نتيجته وأرصدته وحركاته — بلا أي تأثير على بقية الموظفين.</summary>
    private async Task CalculateEmployeeAsync(PayrollRun run, Employee employee, Guid companyId,
        IReadOnlyList<PayrollItem> items, IReadOnlyList<PayrollItemVersion> versions,
        IReadOnlyList<PayrollFormula> formulas, PayrollTaxPolicy? companyTaxPolicy,
        IReadOnlyList<PayrollTaxExemption> exemptions, PayrollHealthInsuranceRule? healthRule,
        PayrollTaxSettings? taxSettings, AppSettings appSettings,
        IReadOnlyDictionary<Guid, PayrollGrossUpItemRule> grossUpRules,
        DateOnly cutoffDate,
        string calculationVersion, ActorContext? actor,
        PayrollAttendanceSettings attendanceSettings, IReadOnlyList<PayrollPolicy> policies,
        PayrollDataProviderService.ProviderContext? providerContext,
        CancellationToken ct)
    {
        var contract = (await _foundation.ListContractsAsync(employee.Id, ct))
            .Where(x => x.EffectiveFrom <= run.SalaryTo &&
                        (x.EffectiveTo is null || x.EffectiveTo >= run.SalaryFrom))
            .OrderByDescending(x => x.EffectiveFrom)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("PAYROLL_CONTRACT_MISSING");
        if (!contract.IsApproved)
            throw new InvalidOperationException("PAYROLL_CONTRACT_NOT_APPROVED");

        var profile = await _foundation.GetProfileAsync(employee.Id, ct);
        var variablesTo = PayrollWindow.ClampTo(run.VariablesFrom, run.VariablesTo, run.CutoffAt);
        var attendance = await _operations.ListAttendanceAsync(run.VariablesFrom, variablesTo, employee.Id, ct);
        var adjustments = await _operations.ListAdjustmentsAsync(run.VariablesFrom, variablesTo, employee.Id, ct);
        var dueAdvanceInstallments = await _operations.ListDueAdvanceInstallmentsAsync(
            employee.Id, run.VariablesFrom, variablesTo, run.Id, ct);
        var duePenalties = await _operations.ListDuePenaltiesAsync(
            employee.Id, run.VariablesFrom, variablesTo, run.Id, ct);

        var scopeType = taxSettings is not null && PayrollTaxScopes.IsValid(taxSettings.ScopeType)
            ? taxSettings.ScopeType.ToUpperInvariant()
            : (employee.BranchId is null ? PayrollTaxScopes.Company : PayrollTaxScopes.Branch);
        var taxBranchId = scopeType == PayrollTaxScopes.Branch ? employee.BranchId : null;
        var period = PayrollStatutoryRepository.PeriodKey(companyId, run.SalaryTo);

        // حلّ ضريبة الموظف من معاملته (سياستها + رصيدها) أو وقوعاً على سياسة الشركة.
        var (treatment, taxPolicy, policyId, treatmentId) =
            await ResolveEmployeeTaxAsync(employee, profile, companyTaxPolicy, run.SalaryTo, ct);
        // معادلة الوعاء الضريبي للسياسة الفعالة — قائمة فارغة تعني السياسة بلا
        // معادلة فيرفض المحرك الحساب باسمها؛ وبلا سياسة لا معادلة أصلاً.
        var taxBaseComponents = taxPolicy is null
            ? null
            : await _statutory.GetTaxBaseComponentsAsync(taxPolicy.Code, ct);
        var previousBalance = await _statutory.GetTaxBalanceAsync(employee.Id, period.TaxPeriodId,
            scopeType, taxBranchId, policyId, treatmentId, profile?.NationalId, ct);
        await _statutory.DeleteTaxTransactionsAsync(run.Id, employee.Id, ct);
        // سياسة نقل الرصيد بين الفروع (B4): في نطاق الفرع مع CARRY_FORWARD يتبع
        // التراكمي السنوي الموظف عبر كل الفروع (حركات السنة كلها) ويُحمل الرصيد
        // الدائن من الفرع السابق كرصيد افتتاحي تحت الفرع الجديد؛ ومع RESET (أو
        // نطاق الشركة حيث الفرع لا يفرّق) يبدأ من رصيد الفرع الحالي فقط كما قبل.
        // الغياب التام لإعداد السنة يقع على CARRY_FORWARD (الافتراضي الموثق).
        var carryForward = string.Equals(
            taxSettings?.BranchCarryPolicy ?? PayrollTaxBranchCarryPolicies.CarryForward,
            PayrollTaxBranchCarryPolicies.CarryForward, StringComparison.OrdinalIgnoreCase);
        var carryAcrossBranches = scopeType == PayrollTaxScopes.Branch && carryForward;
        (decimal Taxable, decimal Withheld) ytd;
        if (carryAcrossBranches)
        {
            ytd = await _statutory.GetTaxYearToDateAcrossScopesAsync(employee.Id, period.TaxPeriodId,
                policyId, treatmentId, profile?.NationalId, ct);
        }
        else
        {
            var scoped = await _statutory.GetTaxYearToDateAsync(employee.Id, period.TaxPeriodId,
                scopeType, taxBranchId, policyId, treatmentId, profile?.NationalId, ct);
            ytd = (scoped.Taxable, scoped.Withheld);
        }
        var carriedCredit = 0m;
        if (carryAcrossBranches && previousBalance is null)
        {
            var otherBalances = await _statutory.ListTaxBalancesForYearAsync(employee.Id,
                period.TaxPeriodId, policyId, treatmentId, profile?.NationalId, ct);
            carriedCredit = otherBalances
                .Where(b => b.BranchId != taxBranchId)
                .OrderByDescending(b => b.TaxWithheldYtd).ThenByDescending(b => b.TaxableIncomeYtd)
                .FirstOrDefault()?.CreditBalance ?? 0m;
        }
        // الرصيد الافتتاحي (بند 7.4): يُضاف مرة واحدة على أساس السنة، ولا يُخزَّن في حركات (لا تكرار).
        var opening = await _openingBalances.GetAsync(employee.Id, period.TaxYearCode, ct);
        var openingTotals = PayrollOpeningBalanceRules.ApplyToYearToDate(ytd.Taxable, ytd.Withheld, opening);

        var branchCode = employee.BranchId is { } branchId
            ? await _statutory.GetBranchCodeAsync(branchId, ct)
            : null;
        var insurancePolicy = await _statutory.GetInsurancePolicyAsync(branchCode, run.SalaryTo, ct);
        // شرائح التأمين المتدرجة للسياسة — فارغة تعني نسبتا السياسة كما قبل.
        var insuranceBrackets = insurancePolicy is null
            ? null
            : await _statutory.ListInsuranceBracketsAsync(insurancePolicy.Id, ct);
        // قاعدة التأمين الصحي الشامل للموظف من حالته الشاملة (أو قاعدة التاريخ كما قبل).
        var (employeeHealthRule, healthApplicable) =
            await _statutory.ResolveEmployeeHealthAsync(profile, healthRule, run.SalaryTo, ct);
        var hireDate = employee.HireDate is { } hire ? DateOnly.FromDateTime(hire) : (DateOnly?)null;
        // التنسيب بطريقة إعدادات الحضور وأيام عطلتها (A6): الغياب ← تقويمية + جمعة/سبت.
        var proration = PayrollProration.Calculate(run.SalaryFrom, run.SalaryTo, hireDate,
            profile?.ServiceEndDate, PayrollProration.ResolveMethod(attendanceSettings.ProrationMethod),
            PayrollProration.ParseWeekendDays(attendanceSettings.WeekendDays));
        var proratedGross = decimal.Round(contract.GrossSalary * proration.Factor, 2);
        var proratedInsurable = contract.InsurableSalary is { } insurable
            ? decimal.Round(insurable * proration.Factor, 2)
            : (decimal?)null;

        // مدخلات البنود بالراتب المنسَّب (أيام تقويمية) + خصم الغياب والإضافي — البندان (أ) و(1)؛
        // وسياسات payroll_policies المحلولة كمتغيرات POLICY_<CODE> — البند (ج).
        var periodDays = run.SalaryTo.DayNumber - run.SalaryFrom.DayNumber + 1;
        var built = PayrollInputsBuilder.BuildInputs(proratedGross, proratedInsurable, periodDays,
            attendanceSettings, items, attendance, adjustments, dueAdvanceInstallments, duePenalties);
        var policyInputs = PayrollPolicyInputs.Resolve(_policyResolver, policies,
            new PayrollPolicyResolutionContext
            {
                CompanyId = companyId, BranchId = employee.BranchId,
                DepartmentId = null, JobId = null,
                PayrollGroupId = profile?.PayrollGroupId, EmployeeId = employee.Id
            },
            run.SalaryTo, built.Values);
        var mergedInputs = new Dictionary<string, decimal>(built.Values, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in policyInputs) mergedInputs[pair.Key] = pair.Value;
        // قيم مزودي بيانات المرتبات (حجوزات/تنفيذ/سطور/عدّاد) كمتغيرات معادلات
        // بنفس آلية POLICY_* — تُقرأ داخل نافذة المتغيرات المقصوصة عند القطع.
        if (providerContext is not null)
        {
            var providerValues = await _providers.ResolveForEmployeeAsync(providerContext,
                employee.Id, employee.BranchId, run.VariablesFrom, variablesTo, ct);
            foreach (var pair in providerValues) mergedInputs[pair.Key] = pair.Value;
        }

        // أيام العمل منذ بداية السنة الضريبية (30/360) لمعادلة السنوية — المادة 10.
        var daysWorkedYtd = PayrollCalculationEngines.TaxYearDaysWorked(
            new DateOnly(run.SalaryTo.Year, 1, 1), hireDate, run.SalaryTo, profile?.ServiceEndDate);

        var breakdown = _calculator.Calculate(new PayrollEmployeeCalculationInput
        {
            EmployeeId = employee.Id, EmployeeName = employee.NameAr, BranchId = employee.BranchId,
            CurrencyCode = contract.CurrencyCode, PeriodFrom = run.SalaryFrom, PeriodTo = run.SalaryTo,
            AsOfDate = run.SalaryTo, CalculationVersion = calculationVersion,
            ContractGross = proratedGross, ContractInsurable = proratedInsurable,
            SalarySuspended = profile?.SalarySuspended ?? false,
            TaxTreatmentCode = profile?.TaxTreatmentCode,
            InsuranceStatusCode = profile?.InsuranceStatusCode,
            NationalityCode = profile?.NationalityCode,
            NonWorkingWives = profile?.NonWorkingWives ?? 0, Dependents = profile?.Dependents ?? 0,
            HealthInsuranceApplicable = healthApplicable,
            SubjectToPayrollTax = appSettings.SubjectToPayrollTax,
            SubjectToSocialInsurance = appSettings.SubjectToSocialInsurance,
            SubjectToHealthInsurance = appSettings.SubjectToHealthInsurance,
            Items = items, Versions = versions, Formulas = formulas,
            Inputs = mergedInputs,
            NonTaxableAdjustments = built.NonTaxableAdjustments,
            NonInsurableAdjustments = built.NonInsurableAdjustments,
            TaxPolicy = taxPolicy, TaxExemptions = exemptions,
            TaxTreatment = treatment,
            TaxBaseComponents = taxBaseComponents,
            DaysWorkedYtd = daysWorkedYtd,
            TaxableIncomeYtd = openingTotals.Taxable,
            TaxWithheldYtd = openingTotals.Withheld,
            TaxCreditBalance = previousBalance?.CreditBalance ?? carriedCredit,
            InsurancePolicy = insurancePolicy, InsuranceBrackets = insuranceBrackets,
            HealthRule = healthApplicable ? employeeHealthRule : null,
            GrossUpRules = grossUpRules
        });

        await PersistResultAsync(run, employee, breakdown, calculationVersion, ct);
        // استهلاك الأقساط والجزاءات المخصومة فعلاً في هذه الدورة (upsert بلا حذف) — الإصلاح 1.
        var loanItem = items.FirstOrDefault(x =>
            string.Equals(x.Code, "LOAN_DEDUCTION", StringComparison.OrdinalIgnoreCase));
        var penaltyItem = items.FirstOrDefault(x =>
            string.Equals(x.Code, "PENALTY_DEDUCTION", StringComparison.OrdinalIgnoreCase));
        await _advances.ConsumePayrollDeductionsAsync(new PayrollEngineConsumptionInput(
            run.Id, employee.Id, run.SalaryTo,
            loanItem?.Id, loanItem?.AccountId, penaltyItem?.Id, penaltyItem?.AccountId,
            dueAdvanceInstallments, duePenalties,
            breakdown.Lines
                .Where(x => string.Equals(x.Code, "LOAN_DEDUCTION", StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.Amount),
            breakdown.Lines
                .Where(x => string.Equals(x.Code, "PENALTY_DEDUCTION", StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.Amount)),
            actor?.UserId, ct);
        await PersistStatutoryAsync(run, employee, companyId, period, scopeType, taxBranchId,
            insurancePolicy, employeeHealthRule, healthApplicable, breakdown, previousBalance,
            policyId, treatmentId, profile?.NationalId, ct);
        await _allocations.SaveForEmployeeAsync(run.Id, companyId, employee.Id, employee.BranchId,
            run.SalaryFrom, run.SalaryTo,
            attendance.Where(x => x.WorkedHours > 0).Select(x => x.WorkDate).Distinct().ToArray(),
            breakdown.GrossAmount,
            Math.Max(0, breakdown.EmployerCost - breakdown.GrossAmount), ct);
        if (proration.Factor < 1m)
            await AddIssueAsync(run.Id, PayrollIssueSeverities.Info, "PAYROLL_PARTIAL_MONTH",
                $"Employee {employee.Code}: prorated {proration.ApplicableDays}/{proration.PeriodDays} days ({proration.Factor:P2})", ct);
        await AuditEmployeeAsync(actor, run, employee, breakdown, calculationVersion, ct);
    }
}
