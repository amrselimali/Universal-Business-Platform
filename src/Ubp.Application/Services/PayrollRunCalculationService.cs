using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed record PayrollRunCalculationSummary(Guid PayrollRunId, int EmployeeCount,
    int CalculatedCount, int SkippedCount, int FailedCount, int BlockingIssueCount, string Status);

/// <summary>
/// تشغيل حساب دورة مرتبات: تحديد النطاق (فروع/موظفون معتمدون)، ثم حساب كل موظف بمحركات
/// الضريبة والتأمينات والتأمين الصحي، وحفظ النتائج والأرصدة والحركات.
/// خطأ موظف واحد لا يُسقط الدورة: يُسجَّل كملاحظة مانعة ويستمر الباقون.
/// </summary>
public sealed partial class PayrollRunCalculationService
{
    private const int BatchSize = 50;
    private readonly IPayrollRunRepository _runs;
    private readonly IPayrollFoundationRepository _foundation;
    private readonly IPayrollConfigurationRepository _configuration;
    private readonly IPayrollOperationsRepository _operations;
    private readonly IPayrollStatutoryRepository _statutory;
    private readonly IPayrollOpeningBalanceRepository _openingBalances;
    private readonly IEmployeeRepository _employees;
    private readonly PayrollEmployeeCalculator _calculator;
    private readonly PayrollAllocationService _allocations;
    private readonly PayrollAuditWriter _audit;
    // استهلاك أقساط السلف والجزاءات المخصومة في الدورة — الإصلاح 1.
    private readonly IEmployeeAdvanceRepository _advances;
    // حلّ سياسات payroll_policies المعتمدة والسارية لكل موظف — البند (ج).
    private readonly PayrollPolicyResolver _policyResolver;
    // حلّ مصادر بيانات المرتبات إلى المزودين (حجوزات/تنفيذ/سطور/عدّاد) + لقطات التوزيع.
    private readonly PayrollDataProviderService _providers;
    // خضوع الشركة للضريبة/التأمينات/الصحة (0268) — يُقرأ مرة للدورة كلها.
    private readonly ISettingsService _settings;
    private readonly PermissionService? _permissions;
    // تطبيق قواعد الحضور داخل الدورة (0286) — اختياري حتى لا تنكسر منشئات الاختبارات.
    private readonly PayrollShiftService? _shiftRules;
    // محرك عمولات التنفيذ وأجر الجلسة (0287) — اختياري كذلك، ومعطّل افتراضياً.
    private readonly PayrollCommissionEngine? _commissions;
    private readonly IPayrollCommissionRepository? _commissionRepository;
    // فحوصات وبوابات المرحلة 3 (0288) — اختيارية، ومعطّلة افتراضياً.
    private readonly PayrollValidationService? _validation;
    public PayrollRunCalculationService(IPayrollRunRepository runs,
        IPayrollFoundationRepository foundation,
        IPayrollConfigurationRepository configuration,
        IPayrollOperationsRepository operations,
        IPayrollStatutoryRepository statutory,
        IPayrollOpeningBalanceRepository openingBalances,
        IEmployeeRepository employees,
        PayrollEmployeeCalculator calculator,
        PayrollAllocationService allocations,
        PayrollAuditWriter audit,
        IEmployeeAdvanceRepository advances,
        PayrollPolicyResolver policyResolver,
        PayrollDataProviderService providers,
        ISettingsService settings, PermissionService? permissions = null,
        PayrollShiftService? shiftRules = null,
        PayrollCommissionEngine? commissions = null,
        PayrollValidationService? validation = null,
        IPayrollCommissionRepository? commissionRepository = null)
    {
        _runs = runs; _foundation = foundation; _configuration = configuration;
        _operations = operations; _statutory = statutory;
        _openingBalances = openingBalances; _employees = employees;
        _calculator = calculator; _allocations = allocations; _audit = audit;
        _advances = advances; _policyResolver = policyResolver;
        _providers = providers; _settings = settings; _permissions = permissions;
        _shiftRules = shiftRules; _commissions = commissions;
        _commissionRepository = commissionRepository; _validation = validation;
    }

    public async Task<PayrollRunCalculationSummary> CalculateRunAsync(Guid runId,
        string calculationVersion, ActorContext? actor = null,
        IReadOnlyCollection<Guid>? branchIds = null, CancellationToken ct = default)
    {
        // حساب الدورة يتطلب فعل «حساب» على شاشة الدورات أو شاشة المراجعة
        // والاعتماد (زر إعادة الحساب فيها — إصلاح المرحلة 3)؛ مسار بلا
        // مستخدم داخلي فقط بلا فحص.
        if (actor is not null && _permissions is not null
            && !await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Calculate, ct)
            && !await _permissions.HasAsync(actor, ScreenCodes.PayrollReviewApproval,
                ActionCodes.Calculate, ct))
            throw new Ubp.Core.Results.ForbiddenException();
        var run = await _runs.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        // قائمة سماح (المرحلة 1): إعادة الحساب للمسودة/الجارية/المحسوبة/
        // المحتاجة تصحيحاً/قيد المراجعة فقط — الملغاة والمعتمدة وما بعدها
        // وأي حالة غير معروفة مقفولة (كانت الملغاة تُعاد حسابها).
        if (run.Status is not (PayrollRunStatuses.Draft or PayrollRunStatuses.Calculating
                or PayrollRunStatuses.Calculated or PayrollRunStatuses.NeedsCorrection
                or PayrollRunStatuses.UnderReview))
            throw new InvalidOperationException("PAYROLL_RUN_LOCKED");

        // قفل قبل الحساب: حساب دورة واحدة في المرة، حتى لا تقرأ دورتان
        // متزامنتان نفس التسوية المعتمدة فتحسبانها مرتين قبل تعليمها.
        await using var calculationLock =
            await _operations.TryAcquirePayrollCalculationLockAsync(ct)
            ?? throw new InvalidOperationException(
                "يوجد حساب دورة مرتبات جارٍ الآن، فلم يبدأ حساب هذه الدورة " +
                "حتى لا تُحسب تسوية واحدة مرتين. انتظر انتهاء الحساب الجاري " +
                "ثم أعد المحاولة.");

        var calculating = await TransitionAsync(run, PayrollRunStatuses.Calculating, ct);
        await _runs.ClearIssuesAsync(runId, ct);
        await _runs.ResetRunEmployeesAsync(runId, ct);

        // بوابات قبل الحساب (0288): استكمال البيانات والتحقق. المانعة
        // توقف الحساب قبل أي موظف وتترك قائمة النقص ملاحظات على الدورة
        // بحالة «تحتاج تصحيحاً»؛ والتنبيهية تُسجَّل ويستمر الحساب.
        var (gateFindings, gateSummary) =
            await RunValidationGatesAsync(run, calculating, ct);
        if (gateSummary is not null) return gateSummary;

        var scope = actor is null ? (branchIds ?? Array.Empty<Guid>()) : BranchScope.Resolve(actor, branchIds);
        var allBranches = actor is null ? scope.Count == 0 : actor.IsSuperAdmin && scope.Count == 0;
        // مرشحو الدورة: النشطون + المنتهية خدمتهم (البند 5) ليدخلوا SkipReasonAsync فيُسجَّل تخطيهم.
        var employees = await _employees.ListRunCandidatesAsync(scope, allBranches, ct);

        var companyId = await _statutory.GetCompanyIdAsync(ct);
        var items = await _configuration.ListItemsAsync(false, ct);
        var versions = new List<PayrollItemVersion>();
        foreach (var item in items) versions.AddRange(await _configuration.ListItemVersionsAsync(item.Id, ct));
        var formulas = await _configuration.ListFormulasAsync(ct);
        // السياسات تُقرآن مرة واحدة للدورة كلها (سياسات البنود 0270)، وسياسة الحضور
        // تُحلّ لكل موظف من ورديته السارية داخل CalculateEmployeeAsync (0276).
        var policies = await _configuration.ListPoliciesAsync(ct);
        var itemPolicies = await _configuration.ListItemPoliciesAsync(null, ct);
        // سياسة الشركة السارية: وقوع احتياطي للموظفين بلا معاملة ضريبية فقط —
        // الموظف ذو المعاملة تُحلّ سياسته من معاملته داخل CalculateEmployeeAsync.
        var companyTaxPolicy = await _statutory.GetTaxPolicyAsync(run.SalaryTo, ct);
        var exemptions = await _statutory.ListTaxExemptionsAsync(run.SalaryTo, ct);
        var healthRule = await _statutory.GetHealthInsuranceRuleAsync(run.SalaryTo, ct);
        var taxSettings = await _statutory.GetTaxSettingsAsync(companyId, run.SalaryTo.Year.ToString("D4"),
            run.SalaryTo, ct);
        // خضوع الشركة (0268): يُقرأ مرة للدورة كلها ويُمرَّر لكل موظف.
        var appSettings = await _settings.GetAsync(ct);
        // تقريب صرف الصافي (0294) من إعدادات المخرجات — يُقرأ مرة
        // للدورة كلها؛ بلا خدمة فحوصات (منشئات اختبارات قديمة) بلا تقريب.
        var netRoundingStep = _validation is null
            ? 0m
            : (await _validation.GetOutputSettingsAsync(ct)).EffectiveNetRoundingStep;
        var grossUpRules = (await _statutory.ListGrossUpRulesAsync(companyId, run.SalaryTo, ct))
            .GroupBy(x => x.PayrollItemId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.EffectiveFrom).First());
        // نافذة القراءة تُقصّ عند لحظة القطع ولا تُنشئ نافذة مقلوبة (PayrollWindow).
        var cutoffDate = PayrollWindow.ClampTo(run.VariablesFrom, run.VariablesTo, run.CutoffAt);

        // مزودو بيانات المرتبات (دورات عادية فقط — دورة التسوية بلا معادلات):
        // مصدر بمزود مجهول/مكرر أو تجميع غير معروف يمنع الدورة كلها بملاحظات
        // مانعة (لا صفر صامت)، قبل حساب أي موظف.
        PayrollDataProviderService.ProviderContext? providerContext = null;
        if (!PayrollRunTypes.IsAdjustment(run.RunType))
        {
            providerContext = await _providers.LoadAsync(ct);
            if (providerContext.BlockingProblems.Count > 0)
            {
                foreach (var problem in providerContext.BlockingProblems)
                    await AddIssueAsync(runId, PayrollIssueSeverities.Blocking,
                        problem, ct);
                var blocked = await TransitionAsync(calculating, PayrollRunStatuses.NeedsCorrection, ct);
                return new PayrollRunCalculationSummary(runId, employees.Count, 0, 0, 0,
                    providerContext.BlockingProblems.Count, blocked.Status);
            }
        }

        // تطبيق قواعد الحضور داخل الدورة (0286): فترة المتغيرات كلها دفعة واحدة
        // قبل حساب أي موظف، فقط لمن ورديته مفعّلة — بلا تفعيل لا كتابة أصلاً
        // ويبقى التطبيق اليدوي لكل موظف كما كان.
        if (_shiftRules is not null && !PayrollRunTypes.IsAdjustment(run.RunType))
        {
            try
            {
                await _shiftRules.ApplyInCycleAsync(
                    employees.Where(e => e.IsActive).Select(e => e.Id).ToList(),
                    run.VariablesFrom, cutoffDate, actor, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await AddIssueAsync(runId, PayrollIssueSeverities.Warning,
                    "PAYROLL_ATTENDANCE_RULES_APPLY_FAILED",
                    "لم تُطبَّق قواعد الحضور داخل الدورة، فبقي الحضور كما هو " +
                    $"قبل الحساب. السبب: {FriendlyDetail(ex)} راجع إعدادات " +
                    "قواعد الحضور ثم أعد الحساب.",
                    "Attendance rules were not applied inside the run, so " +
                    $"attendance stayed as it was. Reason: {FriendlyDetail(ex)} " +
                    "Review the attendance rule settings, then recalculate.", ct);
            }
        }

        var calculated = 0;
        var skipped = 0;
        var failed = 0; var notCalculated = new List<Employee>();
        var calculatedIds = new HashSet<Guid>();
        // تحذير تصنيف البند غير المعروف مرة واحدة لكل بند في الدورة كلها،
        // لا مرة لكل موظف فُعِّل له البند.
        var unknownCategoryWarned = new HashSet<Guid>();

        foreach (var batch in employees.Chunk(BatchSize))
        {
            foreach (var employee in batch)
            {
                if (PayrollRunTypes.IsAdjustment(run.RunType))
                {
                    var outcome = await CalculateAdjustmentRunEmployeeAsync(run, employee, cutoffDate,
                        calculationVersion, actor, runId, ct);
                    if (outcome == PayrollAdjustmentOutcome.Skipped) skipped++;
                    else if (outcome == PayrollAdjustmentOutcome.Calculated) calculated++;
                    else failed++;
                    // المتخطى/الفاشل لا تبقى نتيجته القديمة في الكشف والإجماليات.
                    if (outcome != PayrollAdjustmentOutcome.Calculated)
                        await _runs.DeleteResultAsync(runId, employee.Id, ct);
                    continue;
                }

                var skipReason = await SkipReasonAsync(employee, run, ct);
                if (skipReason is not null)
                {
                    skipped++; notCalculated.Add(employee);
                    await _runs.DeleteResultAsync(runId, employee.Id, ct);
                    await _runs.UpsertRunEmployeeAsync(runId, employee.Id, 1,
                        PayrollRunEmployeeStatuses.Skipped, employee.BranchId, null,
                        calculationVersion, skipReason, ct);
                    var (skipAr, skipEn) = SkipMessage(employee, skipReason);
                    await AddIssueAsync(runId, PayrollIssueSeverities.Warning,
                        skipReason, skipAr, skipEn, ct);
                    continue;
                }

                await _runs.UpsertRunEmployeeAsync(runId, employee.Id, 1,
                    PayrollRunEmployeeStatuses.Calculating, employee.BranchId, null,
                    calculationVersion, null, ct);
                try
                {
                    await CalculateEmployeeAsync(run, employee, companyId, items, versions, formulas,
                        companyTaxPolicy, exemptions, healthRule, taxSettings, appSettings, grossUpRules, cutoffDate,
                        calculationVersion, actor, policies, itemPolicies, providerContext,
                        netRoundingStep, unknownCategoryWarned, ct);
                    calculated++; calculatedIds.Add(employee.Id);
                    await _runs.UpsertRunEmployeeAsync(runId, employee.Id, 1,
                        PayrollRunEmployeeStatuses.Calculated, employee.BranchId, null,
                        calculationVersion, null, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    notCalculated.Add(employee);
                    await _runs.DeleteResultAsync(runId, employee.Id, ct);
                    await _runs.UpsertRunEmployeeAsync(runId, employee.Id, 1,
                        PayrollRunEmployeeStatuses.Failed, employee.BranchId, null,
                        calculationVersion, ErrorCodeOf(ex), ct);
                    await AddIssueAsync(runId, PayrollIssueSeverities.Blocking,
                        "PAYROLL_EMPLOYEE_CALCULATION_FAILED",
                        $"{NameAr(employee)}: فشل حساب مرتبه في الدورة. " +
                        $"السبب: {FriendlyDetail(ex)} صحّح السبب ثم أعد حساب الدورة.",
                        $"{NameEn(employee)}: payroll calculation failed in " +
                        $"this run. Reason: {FriendlyDetail(ex)} Fix the reason, " +
                        "then recalculate the run.", ct);
                }
            }
        }

        // لقطات مصادر البيانات بعد الحساب (سجل تدقيق — فشلها لا يُسقط الدورة).
        if (providerContext is not null)
        {
            try
            {
                var snapshotWarnings = await _providers.WriteSnapshotsAsync(providerContext,
                    run.Id, run.VariablesFrom, cutoffDate, run.CutoffAt, ct);
                foreach (var warning in snapshotWarnings)
                    await AddIssueAsync(runId, PayrollIssueSeverities.Warning,
                        warning, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await AddIssueAsync(runId, PayrollIssueSeverities.Warning,
                    PayrollDataProviderService.SnapshotFailedCode,
                    "لم تُحفظ لقطات مصادر البيانات لهذه الدورة (سجل تدقيق " +
                    $"فقط، ولا يؤثر على مبالغ المرتبات). السبب: {FriendlyDetail(ex)}",
                    "Data-source snapshots for this run were not saved (audit " +
                    $"record only; payroll amounts are unaffected). Reason: " +
                    $"{FriendlyDetail(ex)}", ct);
            }
        }

        // فحص مستحقات الخصم لغير المحسوبين: تنبيه لكل مستحق بلا حساب ولا منع.
        if (!PayrollRunTypes.IsAdjustment(run.RunType))
            await RecordDueDeductionsOfNotCalculatedAsync(
                run, notCalculated, calculatedIds, cutoffDate, ct);

        // فحص تسويات «ضمن المرتب» المرتبطة بالدورة: ما لم يدخل احتسابها
        // يُسمّى في ملاحظاتها بالاسم والمبلغ والبند والسبب — بلا منع اعتماد.
        await RecordRunSettlementsNotEnteredAsync(run, ct);

        // الصافي السالب (0313): سلفة مصدرها الدورة + تنبيه غير مانع، وتُرحَّل للدورة
        // القادمة — قبل الفحوصات كي تظهر ملاحظتها مع بقية ملاحظات الدورة.
        await ApplyNegativeNetAdvancesAsync(run, ct);

        // فحوصات قبل الاعتماد (0288) على النتائج والبيانات الحالية:
        // المانعة تنقل الدورة «تحتاج تصحيحاً» بآلية الملاحظات القائمة.
        await RecordValidationChecksAsync(run, gateFindings, ct);

        var totals = await _runs.GetTotalsAsync(runId, ct);
        var target = totals.BlockingIssueCount > 0
            ? PayrollRunStatuses.NeedsCorrection
            : PayrollRunStatuses.Calculated;
        var current = await _runs.GetAsync(runId, ct) ?? calculating;
        var finalStatus = await TransitionAsync(current, target, ct);

        if (actor is not null)
            await _audit.WriteAsync(actor, "payroll_runs", runId.ToString(), "CALCULATE", null, new
            {
                run_id = runId, version = calculationVersion, calculated, skipped, failed,
                blocking = totals.BlockingIssueCount, totals.NetAmount
            }, ct);

        return new PayrollRunCalculationSummary(runId, employees.Count, calculated, skipped, failed,
            totals.BlockingIssueCount, finalStatus.Status);
    }

}
