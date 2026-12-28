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
        decimal netRoundingStep, ISet<Guid> unknownCategoryWarned,
        CancellationToken ct)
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
        // تسويات يدوية «ضمن المرتب» مرتبطة بهذه الدورة: تدخل احتسابها فوق بندها.
        var runSettlements = await _operations.ListRunPayrollSettlementsAsync(
            run.Id, employee.Id, ct);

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
                    $"{NameAr(employee)}: لا يوجد له أي حضور في فترة " +
                    $"المتغيرات ({run.VariablesFrom:dd/MM/yyyy} - " +
                    $"{variablesTo:dd/MM/yyyy})، فلم يُطبَّق خصم الأيام " +
                    "المفقودة عليه. راجع حضوره أو إجازاته قبل الاعتماد.",
                    $"{NameEn(employee)}: has no attendance at all in the " +
                    $"variables period ({run.VariablesFrom:dd/MM/yyyy} - " +
                    $"{variablesTo:dd/MM/yyyy}), so the missing-day deduction " +
                    "was not applied. Review attendance or leave before approval.",
                    ct);
            }
            // حالات بصمة ناقصة قبل الحساب (0286): تنبيه يوجّه لقائمة الحالات في
            // شاشة الحضور للاعتماد/التعديل — لا استكمال تلقائي في الحساب.
            var incompleteDays = PayrollAttendancePhase1Rules.IncompletePunchDays(attendance);
            if (effectiveAttendance.IncompletePunchEnabled && incompleteDays > 0)
                await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                    "PAYROLL_INCOMPLETE_PUNCH",
                    $"{NameAr(employee)}: عنده {incompleteDays} يوم بصمة " +
                    "ناقصة في فترة المتغيرات (دخول بلا خروج، أو خروج بلا دخول، " +
                    "أو يوم بلا أي بصمة ولا ساعات مسجلة). " +
                    "راجعها واعتمدها أو عدّلها من شاشة الحضور قبل اعتماد الدورة.",
                    $"{NameEn(employee)}: has {incompleteDays} day(s) with an " +
                    "incomplete punch in the variables period (in without " +
                    "out, out without in, or a day with no punch and no " +
                    "recorded hours). Review and approve or fix them in the " +
                    "attendance screen before approving the run.", ct);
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
        var (ytd, carriedCredit) = await ResolveTaxYearToDateAsync(run, employee,
            period, scopeType, taxBranchId, policyId, treatmentId, profile,
            taxSettings, previousBalance, ct);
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
            latenessEnabled, meterUnits, dueEmployeeSessions, runSettlements);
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
        // مدخل بند الإضافي = المحسوب من الحضور + تسوياته (يدوية و«ضمن
        // المرتب»)؛ بند المعادلة يقرأ OVERTIME_AMOUNT المحسوب وحده ويجمع
        // التسوية فوقه في المنسّق، واليدوي يقرأ هذا المدخل كما هو.
        mergedInputs[PayrollInputsBuilder.OvertimeItemCode] =
            built.Values.GetValueOrDefault("OVERTIME_AMOUNT")
            + built.ItemAdjustments.GetValueOrDefault(
                PayrollInputsBuilder.OvertimeItemCode);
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
            ItemAdjustments = built.ItemAdjustments,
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

        await RecordCalculatorNotesAsync(run, employee, breakdown, ct);
        // بند بتصنيف غير معروف دخل حساب هذا الموظف فحُسب خصماً: تنبيه
        // صريح مرة واحدة لكل بند في الدورة (لا منع اعتماد، ولا تغيير
        // حساب) — والمرتب الموقوف لم تُحسب بنوده أصلاً فلا تنبيه عنه.
        if (!(profile?.SalarySuspended ?? false))
        {
            foreach (var item in PayrollItemCategoryWarning.SelectNew(
                         basis.ActivatedItems, unknownCategoryWarned))
            {
                var (warningAr, warningEn) =
                    PayrollItemCategoryWarning.Message(item);
                await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                    PayrollItemCategoryWarning.Code, warningAr, warningEn, ct);
            }
        }
        await PersistResultAsync(run, employee, breakdown, calculationVersion, ct);
        // (0303) تعليم التسويات التي دخلت سطره بـ calculated + رقم الدورة (منع التكرار).
        await MarkAppliedAdjustmentsAsync(run, adjustments, basis, breakdown, ct);
        await ConsumeDeductionsAsync(run, employee, items, breakdown,
            dueAdvanceInstallments, duePenalties, dueEmployeeSessions, actor, ct);
        await PersistStatutoryAsync(run, employee, companyId, period, scopeType, taxBranchId,
            insurancePolicy, employeeHealthRule, healthApplicable, breakdown, previousBalance,
            policyId, treatmentId, profile?.NationalId, ct);
        await _allocations.SaveForEmployeeAsync(run.Id, companyId, employee.Id, employee.BranchId,
            run.SalaryFrom, run.SalaryTo,
            attendance.Where(x => x.WorkedHours > 0).Select(x => x.WorkDate).Distinct().ToArray(),
            breakdown.GrossAmount,
            Math.Max(0, breakdown.EmployerCost - breakdown.GrossAmount), ct);
        if (proration.Factor < 1m)
            await AddIssueAsync(run.Id, PayrollIssueSeverities.Info,
                "PAYROLL_PARTIAL_MONTH",
                $"{NameAr(employee)}: حُسب مرتبه عن جزء من الفترة " +
                $"({proration.ApplicableDays} من {proration.PeriodDays} يوم، " +
                $"بنسبة {proration.Factor:P2}) لأنه لم يعمل الفترة كاملة.",
                $"{NameEn(employee)}: pay was calculated for part of the " +
                $"period ({proration.ApplicableDays} of {proration.PeriodDays} " +
                $"days, {proration.Factor:P2}) because they did not work the " +
                "full period.", ct);
        await AuditEmployeeAsync(actor, run, employee, breakdown, calculationVersion, ct);
    }
}
