using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed partial class PayrollRunCalculationService
{
    /// <summary>يحسب موظفاً واحداً ويحفظ نتيجته وأرصدته وحركاته — بلا أي تأثير على بقية الموظفين.</summary>
    private async Task CalculateEmployeeAsync(PayrollRun run, Employee employee, Guid companyId,
        IReadOnlyList<PayrollItem> items, IReadOnlyList<PayrollItemVersion> versions,
        IReadOnlyList<PayrollFormula> formulas, PayrollTaxPolicy? companyTaxPolicy,
        IReadOnlyList<PayrollTaxExemption> exemptions, PayrollHealthInsuranceRule? healthRule,
        PayrollTaxSettings? taxSettings, AppSettings appSettings,
        IReadOnlyDictionary<Guid, PayrollGrossUpItemRule> grossUpRules,
        DateOnly cutoffDate,
        string calculationVersion, ActorContext? actor,
        IReadOnlyList<PayrollPolicy> policies,
        IReadOnlyList<PayrollItemPolicy> itemPolicies,
        PayrollDataProviderService.ProviderContext? providerContext,
        decimal netRoundingStep, CancellationToken ct)
    {
        // أساس المرتب اليدوي (0270): مجموع البنود الثابتة المفعّلة يحلّ محل عقد
        // الموظف — والعقد (إن وُجد) لا يقدّم إلا عملته؛ فبلا عقد وبلا بنود مفعّلة
        // يُحسب الموظف بإجمالي صفر بلا رفض (السيناريو 10)، وبلا سطر BASIC احتياطي.
        var contracts = await _foundation.ListContractsAsync(employee.Id, ct);
        var contract = contracts
            .Where(x => x.EffectiveFrom <= run.SalaryTo &&
                        (x.EffectiveTo is null || x.EffectiveTo >= run.SalaryFrom))
            .OrderByDescending(x => x.EffectiveFrom)
            .FirstOrDefault();
        var currencyCode = contract?.CurrencyCode ?? "EGP";

        var profile = await _foundation.GetProfileAsync(employee.Id, ct);
        var variablesTo = PayrollWindow.ClampTo(run.VariablesFrom, run.VariablesTo, run.CutoffAt);
        var attendance = await _operations.ListAttendanceAsync(run.VariablesFrom, variablesTo, employee.Id, ct);
        var adjustments = await _operations.ListAdjustmentsAsync(run.VariablesFrom, variablesTo,
            employee.Id, run.Id, ct);
        var dueAdvanceInstallments = await _operations.ListDueAdvanceInstallmentsAsync(
            employee.Id, run.VariablesFrom, variablesTo, run.Id, ct);
        var duePenalties = await _operations.ListDuePenaltiesAsync(
            employee.Id, run.VariablesFrom, variablesTo, run.Id, ct);
        // جلسات الموظفين المرحّلة غير المسوّاة حتى نهاية الفترة (0301).
        var dueEmployeeSessions = await _operations.ListDueEmployeeSessionsAsync(
            employee.Id, variablesTo, run.Id, ct);

        // سياسة الحضور الفعالة لهذا الموظف من **ورديته السارية** (0276)، ثم سياسات
        // البنود (سياستا الإضافي/الغياب تغلبانها)، ثم التنسيب بها، ثم أساس البنود اليدوية.
        var shiftPolicy = await _configuration.GetEmployeeAttendancePolicyAsync(
            employee.Id, run.SalaryTo, ct);
        var effectiveAttendance = PayrollManualItems.ResolveAttendanceSettings(
            shiftPolicy, items, itemPolicies, run.SalaryTo);
        var latenessEnabled = PayrollManualItems.ResolveLatenessEnabled(await _configuration
            .GetEmployeeLatenessDeductionEnabledAsync(employee.Id, run.SalaryTo, ct), items, itemPolicies, run.SalaryTo);
        var meterUnits = await _operations.MeterUnitsTotalAsync(employee.Id, run.VariablesFrom, variablesTo, ct);
        var hireDate = employee.HireDate is { } hire ? DateOnly.FromDateTime(hire) : (DateOnly?)null;
        var proration = PayrollProration.Calculate(run.SalaryFrom, run.SalaryTo, hireDate,
            profile?.ServiceEndDate, PayrollProration.ResolveMethod(effectiveAttendance.ProrationMethod),
            PayrollProration.ParseWeekendDays(effectiveAttendance.WeekendDays));
        var employeeItems = await _configuration.ListEmployeeItemsAsync(employee.Id, ct);
        // عمولات التنفيذ (0287): عند تفعيل المحرك واختيار بند وتفعيله
        // للموظف تخرج خلية البند من أساس العقد ويدخل مبلغ المحرك بدلاً منها.
        var (commissionSettings, commissionItem, commissionActivated, commissionItemIds) =
            await ResolveCommissionAsync(items, employeeItems, ct);
        var basis = PayrollManualItems.ComputeBasis(items, employeeItems, itemPolicies,
            run.SalaryTo, proration.Factor,
            commissionActivated ? commissionItemIds : null);
        var proratedGross = basis.ContractGross;
        var proratedInsurable = basis.InsurableFixed;

        // قاعدة الغياب لليوم بلا صف (0271): تُحسب من نافذة المتغيرات نفسها
        // التي تُقرأ منها صفوف الحضور — فأيام بعد القطع لا تُحسب غياباً.
        var missingRule = PayrollManualItems.ResolveMissingAbsenceRule(
            items, itemPolicies, run.SalaryTo);
        var missingAbsenceHours = 0m;
        {
            var approvedLeaves = await _operations.ListLeavesAsync(
                run.VariablesFrom, variablesTo, employee.Id, ct);
            var (approvedLeaveDates, paidLeaveDates, unpaidLeaveDates) =
                PayrollAttendancePhase1Rules.LeaveDateSets(
                    approvedLeaves, run.VariablesFrom, variablesTo);
            // إجازة مدفوعة معتمدة تمسح غياب صف اليومية (0286) عند تفعيلها.
            attendance = PayrollAttendancePhase1Rules.ClearPaidLeaveAbsence(
                attendance, paidLeaveDates, effectiveAttendance.PaidLeaveClearsAbsence);
            if (missingRule.Enabled)
                missingAbsenceHours = PayrollManualItems.ComputeMissingAbsenceHours(
                    run.VariablesFrom, variablesTo, hireDate, profile?.ServiceEndDate,
                    attendance, approvedLeaveDates, effectiveAttendance,
                    profile?.TimeManagementEnabled ?? false, missingRule, unpaidLeaveDates);
            // إجازة معتمدة غير مدفوعة تُخصم تلقائياً بنفس أساس الغياب (0284).
            missingAbsenceHours += PayrollManualItems.ComputeUnpaidLeaveHours(
                run.VariablesFrom, variablesTo, approvedLeaves, attendance,
                effectiveAttendance.HoursPerDay);
            // نشط بلا حضور طوال الفترة (0286): تنبيه/ملاحظة مانعة حسب إعداد
            // الوردية بدل خصم الشهر كاملاً — بلا تفعيل يبقى الخصم كما كان.
            var alertMode = PayrollNoAttendanceAlertModes.Normalize(
                effectiveAttendance.NoAttendanceAlertMode);
            if (alertMode != PayrollNoAttendanceAlertModes.Off
                && PayrollAttendancePhase1Rules.HasNoAttendance(
                    attendance, approvedLeaveDates.Count > 0))
            {
                missingAbsenceHours = 0m;
                await AddIssueAsync(run.Id,
                    alertMode == PayrollNoAttendanceAlertModes.Blocking
                        ? PayrollIssueSeverities.Blocking : PayrollIssueSeverities.Warning,
                    "PAYROLL_NO_ATTENDANCE_PERIOD",
                    $"Employee {employee.Code}: no attendance in the variables period " +
                    $"({run.VariablesFrom:yyyy-MM-dd}..{variablesTo:yyyy-MM-dd}); " +
                    "missing-day deduction was not applied.", ct);
            }
            // حالات بصمة ناقصة قبل الحساب (0286): تنبيه يوجّه لقائمة الحالات في
            // شاشة الحضور للاعتماد/التعديل — لا استكمال تلقائي في الحساب.
            var incompleteDays = PayrollAttendancePhase1Rules.IncompletePunchDays(attendance);
            if (effectiveAttendance.IncompletePunchEnabled && incompleteDays > 0)
                await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                    "PAYROLL_INCOMPLETE_PUNCH",
                    $"Employee {employee.Code}: {incompleteDays} incomplete punch day(s) " +
                    "in the variables period; review them in the attendance screen " +
                    "before approving the run.", ct);
        }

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
        // المرحلة 1 — لا حذف مبكر لحركات ضريبة الدورة: تُستبعد حركات هذه
        // الدورة من قراءة التراكمي أدناه (excludeRunId) وتبقى في مكانها حتى
        // ينجح حساب الموظف، فيحذفها ReplaceTaxTransactions ويكتب الجديدة
        // ذرياً في معاملة واحدة؛ فشل الحساب يترك التراكمي متسقاً كما كان.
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
                policyId, treatmentId, profile?.NationalId, run.Id, ct);
        }
        else
        {
            var scoped = await _statutory.GetTaxYearToDateAsync(employee.Id, period.TaxPeriodId,
                scopeType, taxBranchId, policyId, treatmentId, profile?.NationalId, run.Id, ct);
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
        // مدخلات البنود بالراتب المنسَّب (أيام تقويمية) + خصم الغياب والإضافي — البندان (أ) و(1)؛
        // وسياسات payroll_policies المحلولة كمتغيرات POLICY_<CODE> — البند (ج).
        // البنود المفعّلة فقط تدخل الحساب (0270)، والخلايا الثابتة المنسَّبة تُضاف
        // فوق تسويات البند، وقيمة الإضافي المحسوبة تُنشر باسم كود بندها أيضاً.
        var periodDays = run.SalaryTo.DayNumber - run.SalaryFrom.DayNumber + 1;
        var built = PayrollInputsBuilder.BuildInputs(proratedGross, proratedInsurable, periodDays,
            effectiveAttendance, basis.ActivatedItems, attendance, adjustments,
            dueAdvanceInstallments, duePenalties, missingAbsenceHours, profile?.HourlyRate,
            latenessEnabled, meterUnits, dueEmployeeSessions);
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
        foreach (var (code, cell) in basis.CellInputs)
            mergedInputs[code] = cell + built.Values.GetValueOrDefault(code);
        mergedInputs[PayrollInputsBuilder.OvertimeItemCode] =
            built.Values.GetValueOrDefault("OVERTIME_AMOUNT");
        // قيم مزودي بيانات المرتبات (حجوزات/تنفيذ/سطور/عدّاد) كمتغيرات معادلات
        // بنفس آلية POLICY_* — تُقرأ داخل نافذة المتغيرات المقصوصة عند القطع.
        if (providerContext is not null)
        {
            var providerValues = await _providers.ResolveForEmployeeAsync(providerContext,
                employee.Id, employee.BranchId, run.VariablesFrom, variablesTo, ct);
            foreach (var pair in providerValues) mergedInputs[pair.Key] = pair.Value;
        }

        // نسبة الإدارة على تحصيل الفرع (0291): إعداد يُقرأ لكل موظف من جدول
        // النسب لفرعه، وصفر لمن لا سجل له أو سجله معطّل أو لم يسر بعد. حقن
        // متغير صفر لا يغيّر أي حساب قائم: الصيغ التي لا تذكره لا تتأثر.
        mergedInputs[PayrollBranchAdminFee.PercentVariable] =
            _commissionRepository is null || employee.BranchId is not { } adminBranchId
                ? 0m
                : await _commissionRepository.BranchAdminPercentAsync(employee.Id,
                    adminBranchId, variablesTo, ct);

        // عمولة المحرك وحارس أجر الجلسة (0287) — التفاصيل في الجزء Commissions.
        await ApplyCommissionsAsync(run, employee, commissionSettings, commissionItem,
            commissionActivated, built, mergedInputs, variablesTo, proratedGross, items, employeeItems, ct);

        // أيام العمل منذ بداية السنة الضريبية (30/360) لمعادلة السنوية — المادة 10.
        var daysWorkedYtd = PayrollCalculationEngines.TaxYearDaysWorked(
            new DateOnly(run.SalaryTo.Year, 1, 1), hireDate, run.SalaryTo, profile?.ServiceEndDate);

        // الإصدارات الفعالة للبنود المفعّلة: سياسة البند تغلب إصداره المخزّن،
        // والمخزّن يغلب اليدوي الافتراضي (بلا كتابة) — 0270.
        var effectiveVersions = basis.ActivatedItems
            // بند العمولة (0287) يدوي دائماً عند تفعيل المحرك: قيمته مبلغه.
            .Select(item => commissionActivated && commissionItemIds.Contains(item.Id)
                ? new PayrollItemVersion { Id = Guid.NewGuid(), PayrollItemId = item.Id,
                    EffectiveFrom = run.SalaryFrom, CalculationType = "manual",
                    RoundingMode = "none", IsApproved = true }
                : PayrollManualItems.ResolveVersion(item,
                    PayrollManualItems.EffectiveDbVersion(versions, item.Id, run.SalaryTo),
                    PayrollManualItems.EffectivePolicy(itemPolicies, item.Id, run.SalaryTo),
                    formulas))
            .ToList();
        var breakdown = _calculator.Calculate(new PayrollEmployeeCalculationInput
        {
            EmployeeId = employee.Id, EmployeeName = employee.NameAr, BranchId = employee.BranchId,
            CurrencyCode = currencyCode, PeriodFrom = run.SalaryFrom, PeriodTo = run.SalaryTo,
            AsOfDate = run.SalaryTo, CalculationVersion = calculationVersion,
            // الوعاء التأميني = مجموع سطور البنود الخاضعة للتأمين (null هنا فيعتمد
            // الحاسب على مجموع السطور لا على عقد — 0270)؛ ومتغير INSURABLE لبنود
            // النسبة = مجموع البنود الثابتة المفعّلة الخاضعة للتأمين (المرحلة 1).
            ContractGross = proratedGross, ContractInsurable = null,
            InsurableFixedAmount = basis.InsurableFixed,
            SalarySuspended = profile?.SalarySuspended ?? false,
            TaxTreatmentCode = profile?.TaxTreatmentCode,
            InsuranceStatusCode = profile?.InsuranceStatusCode,
            NationalityCode = profile?.NationalityCode,
            NonWorkingWives = profile?.NonWorkingWives ?? 0, Dependents = profile?.Dependents ?? 0,
            HealthInsuranceApplicable = healthApplicable,
            SubjectToPayrollTax = appSettings.SubjectToPayrollTax,
            SubjectToSocialInsurance = appSettings.SubjectToSocialInsurance,
            SubjectToHealthInsurance = appSettings.SubjectToHealthInsurance,
            Items = basis.ActivatedItems, Versions = effectiveVersions, Formulas = formulas,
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
            GrossUpRules = grossUpRules, NetRoundingStep = netRoundingStep
        });

        await PersistResultAsync(run, employee, breakdown, calculationVersion, ct);
        // (0303) تعليم التسويات التي دخلت سطره بـ calculated + رقم الدورة (منع التكرار).
        await MarkAppliedAdjustmentsAsync(run, adjustments, basis, ct);
        // استهلاك الأقساط والجزاءات المخصومة فعلاً في هذه الدورة (upsert بلا حذف) — الإصلاح 1.
        var loanItem = items.FirstOrDefault(x =>
            string.Equals(x.Code, "LOAN_DEDUCTION", StringComparison.OrdinalIgnoreCase));
        var penaltyItem = items.FirstOrDefault(x =>
            string.Equals(x.Code, "PENALTY_DEDUCTION", StringComparison.OrdinalIgnoreCase));
        var sessionItem = items.FirstOrDefault(x =>
            string.Equals(x.Code, "EMPLOYEE_SESSION_DEDUCTION", StringComparison.OrdinalIgnoreCase));
        await _advances.ConsumePayrollDeductionsAsync(new PayrollEngineConsumptionInput(
            run.Id, employee.Id, run.SalaryTo,
            loanItem?.Id, loanItem?.AccountId, penaltyItem?.Id, penaltyItem?.AccountId,
            dueAdvanceInstallments, duePenalties,
            breakdown.Lines
                .Where(x => string.Equals(x.Code, "LOAN_DEDUCTION", StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.Amount),
            breakdown.Lines
                .Where(x => string.Equals(x.Code, "PENALTY_DEDUCTION", StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.Amount),
            sessionItem?.Id, sessionItem?.AccountId, dueEmployeeSessions,
            breakdown.Lines
                .Where(x => string.Equals(x.Code, "EMPLOYEE_SESSION_DEDUCTION", StringComparison.OrdinalIgnoreCase))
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
