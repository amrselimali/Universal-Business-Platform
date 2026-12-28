using System.Text;
using Ubp.Core;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تقارير المرتبات: السجل، الكشف التفصيلي، فروق الفترات، تراكم الضريبة، تكلفة صاحب العمل،
/// والاستثناءات — كلها قراءة فقط من نتائج التشغيل القائمة، مع تصدير CSV.
/// </summary>
public sealed partial class PayrollReportingService
{
    private readonly IPayrollReportingRepository _reports;
    private readonly IPayrollRunRepository _runs;
    private readonly IPayrollStatutoryRepository _statutory;
    // إعدادات مخرجات المرحلة 3 (0288) — اختيارية حتى لا تنكسر المنشئات.
    private readonly IPayrollValidationRepository? _validation;
    // تقرير الإيرادات: مزودو البيانات (تحصيل الفرع) وإعدادات العمولات
    // (أساس الإيراد) — اختياريان حتى لا تنكسر المنشئات القائمة.
    private readonly IEnumerable<IPayrollDataProvider>? _providers;
    private readonly IPayrollCommissionRepository? _commissions;
    // إعدادات سداد الموظفين (0309) — لملف الدفع البنكي؛ اختياري حتى لا تنكسر المنشئات.
    private readonly IPayrollFoundationRepository? _foundation;
    // حجب الإدارة العليا (0326) — اختياريان حتى لا تنكسر منشئات الاختبارات؛
    // بلا حارس يُعتمد علم الفاعل وسياق الطلب، والافتراضي الإخفاء.
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly IEmployeeRepository? _employees;
    private readonly SeniorVisibilityContext _seniorContext;

    public PayrollReportingService(IPayrollReportingRepository reports, IPayrollRunRepository runs,
        IPayrollStatutoryRepository statutory,
        IPayrollValidationRepository? validation = null,
        IEnumerable<IPayrollDataProvider>? providers = null,
        IPayrollCommissionRepository? commissions = null,
        IPayrollFoundationRepository? foundation = null,
        SeniorVisibilityGuard? seniorGuard = null,
        IEmployeeRepository? employees = null,
        SeniorVisibilityContext? seniorContext = null)
    {
        _reports = reports;
        _runs = runs;
        _statutory = statutory;
        _validation = validation;
        _providers = providers;
        _commissions = commissions;
        _foundation = foundation;
        _seniorGuard = seniorGuard;
        _employees = employees;
        _seniorContext = seniorContext ?? new SeniorVisibilityContext();
    }

    /// <summary>
    /// حسم رؤية الإدارة العليا للفاعل (نقاط التصدير تبني فاعلاً غير
    /// محسوم) وتثبيتها في سياق الطلب لتقرأها المستودعات — 0326.
    /// </summary>
    internal async Task<bool> ResolveSeniorAsync(ActorContext? actor, CancellationToken ct)
    {
        if (actor is null) return _seniorContext.CanViewSeniorManagement;
        var canView = _seniorGuard is not null
            ? await _seniorGuard.ResolveAsync(actor, ct)
            : actor.CanViewSeniorManagement;
        _seniorContext.Resolve(canView);
        return canView;
    }

    /// <summary>معرّفات المحجوبين عن العارض الحالي — فارغة لمن يراهم.</summary>
    internal async Task<IReadOnlySet<Guid>> HiddenEmployeeIdsAsync(CancellationToken ct)
    {
        if (_seniorContext.CanViewSeniorManagement || _employees is null)
            return new HashSet<Guid>();
        return (await _employees.ListSeniorManagementAsync(ct))
            .Select(e => e.Id).ToHashSet();
    }

    /// <summary>
    /// قسيمة/إيصال موظف بعينه: المحجوب مرفوض كغير موجود إلا قسيمة
    /// الموظف نفسه بحسابه المرتبط (allowSelf) — يعيد هل يُضمَّن
    /// المحجوب في الاستعلام (ذاته أو من يراهم).
    /// </summary>
    internal async Task<bool> EnsurePayslipVisibleAsync(ActorContext? actor,
        Guid employeeId, CancellationToken ct)
    {
        if (actor is null) return _seniorContext.CanViewSeniorManagement;
        if (_seniorGuard is not null)
        {
            var employee = await _seniorGuard.EnsureVisibleAsync(actor, employeeId,
                allowSelf: true, ct);
            return employee.IsSeniorManagement;
        }
        var canView = await ResolveSeniorAsync(actor, ct);
        if (canView || _employees is null) return canView;
        var target = await _employees.GetAsync(employeeId, ct)
            ?? throw new NotFoundAppException();
        if (!target.IsSeniorManagement) return false;
        if (target.UserId is { } userId && userId == actor.UserId) return true;
        throw new NotFoundAppException();
    }

    private async Task<PayrollOutputSettings> OutputSettingsAsync(CancellationToken ct) =>
        _validation is null
            ? new PayrollOutputSettings()
            : await _validation.GetOutputSettingsAsync(ct);

    /// <summary>
    /// سجل الدورة للعرض: صفوف المحجوبين غائبة بلا صلاحية، وعلم
    /// IncludesHiddenEmployees على الصفوف إن شمل الإجمالي محجوبين.
    /// </summary>
    public async Task<IReadOnlyList<PayrollRegisterRow>> RegisterAsync(Guid runId,
        CancellationToken ct = default, ActorContext? actor = null)
    {
        await ResolveSeniorAsync(actor, ct);
        var rows = await _reports.RegisterAsync(runId, ct);
        if (!_seniorContext.CanViewSeniorManagement)
        {
            var all = await _reports.RegisterAsync(runId, ct,
                includeSeniorManagement: true);
            if (all.Count > rows.Count)
                foreach (var row in rows) row.IncludesHiddenEmployees = true;
        }
        return rows;
    }

    /// <summary>
    /// ترشيح عرض/تصدير السجل (0370): عند تفعيل الخيار يختفي من
    /// إجمالي استحقاقه وخصوماته وصافيه وكل سطور بنوده صفر. الإجماليات
    /// وعدد الموظفين من النتائج المخزنة كما هي، والقسيمة لا تتأثر.
    /// </summary>
    private async Task<IReadOnlyList<PayrollRegisterRow>> VisibleRegisterAsync(
        Guid runId, IReadOnlyList<PayrollRegisterRow> rows,
        PayrollOutputSettings settings, CancellationToken ct)
    {
        if (!settings.HideZeroEmployees || rows.Count == 0) return rows;
        var results = await _runs.ListResultsAsync(runId, ct);
        var nonzeroResults = (await _runs.ListRunResultDetailsAsync(runId, ct))
            .Where(d => d.Amount != 0m).Select(d => d.PayrollResultId).ToHashSet();
        var zeroEmployees = results
            .Where(r => r.GrossAmount == 0m && r.DeductionsAmount == 0m
                && r.NetAmount == 0m && !nonzeroResults.Contains(r.Id))
            .Select(r => r.EmployeeId).ToHashSet();
        return rows.Where(r => !zeroEmployees.Contains(r.EmployeeId)).ToList();
    }

    /// <summary>صف سجل موظف لقسيمته/إيصاله — ذاته المحجوب مسموح (0326).</summary>
    public async Task<PayrollRegisterRow?> PayslipRegisterRowAsync(Guid runId,
        Guid employeeId, ActorContext? actor = null, CancellationToken ct = default)
    {
        var includeSenior = await EnsurePayslipVisibleAsync(actor, employeeId, ct);
        return (await _reports.RegisterAsync(runId, ct, includeSenior))
            .FirstOrDefault(r => r.EmployeeId == employeeId);
    }

    /// <summary>
    /// قسيمة بأسماء البنود (0288)؛ وعند تفعيل تجميع بنود الحضور من
    /// الشاشة تُجمَّع البنود المختارة في سطر واحد باسم مضبوط من الشاشة
    /// بمجموع مبالغها — بلا أي تغيير في النتيجة المحفوظة. سطور الأسس
    /// المعلوماتية (تكلفة صاحب العمل ووعاء التأمين الصحي) مخفية من
    /// القسيمة في كل مواضع عرضها للموظف — تقارير وطباعة/PDF وتصدير —
    /// وتبقى في الحساب وتفصيل النتيجة؛ الصافي لا يتغير.
    /// </summary>
    public async Task<IReadOnlyList<PayrollPayslipRow>> PayslipAsync(Guid runId,
        Guid employeeId, CancellationToken ct = default, ActorContext? actor = null)
    {
        var includeSenior = await EnsurePayslipVisibleAsync(actor, employeeId, ct);
        var rows = PayrollResultDetailDisplay.FilterPayslipLines(
            await _reports.PayslipAsync(runId, employeeId, ct, includeSenior));
        if (_validation is null) return rows;
        var settings = await OutputSettingsAsync(ct);
        if (!settings.GroupAttendanceItems) return rows;
        var groupIds = (await _validation.ListGroupItemIdsAsync(ct)).ToHashSet();
        if (groupIds.Count == 0) return rows;
        var grouped = rows.Where(r => r.PayrollItemId is { } id && groupIds.Contains(id))
            .ToList();
        if (grouped.Count == 0) return rows;
        var result = rows.Except(grouped).ToList();
        result.Add(new PayrollPayslipRow
        {
            ItemCode = "",
            ItemNameAr = settings.AttendanceGroupLabelAr,
            ItemNameEn = settings.AttendanceGroupLabelEn,
            IsGroup = true,
            Amount = grouped.Sum(r => r.Amount),
            FormulaReference = string.Join("؛ ",
                grouped.Select(r => $"{r.DisplayName()} {r.Amount:0.00}"))
        });
        return result;
    }

    public Task<IReadOnlyList<PayrollVarianceRow>> VarianceAsync(Guid runId, Guid? previousRunId,
        CancellationToken ct = default) => _reports.VarianceAsync(runId, previousRunId, ct);

    public Task<IReadOnlyList<PayrollTaxAccumulationRow>> TaxAccumulationAsync(DateOnly from, DateOnly to,
        CancellationToken ct = default) => _reports.TaxAccumulationAsync(from, to, ct);

    public Task<IReadOnlyList<PayrollEmployerCostRow>> EmployerCostAsync(Guid runId,
        CancellationToken ct = default) => _reports.EmployerCostAsync(runId, ct);

    /// <summary>استثناءات الدورة للعرض: أسماء المحجوبين مقنّعة (0326).</summary>
    public async Task<IReadOnlyList<PayrollRunIssue>> ExceptionsAsync(Guid runId,
        CancellationToken ct = default, ActorContext? actor = null)
    {
        await ResolveSeniorAsync(actor, ct);
        return await MaskIssuesAsync(await _runs.ListIssuesAsync(runId, ct), ct);
    }

    internal async Task<IReadOnlyList<PayrollRunIssue>> MaskIssuesAsync(
        IReadOnlyList<PayrollRunIssue> issues, CancellationToken ct)
    {
        if (_seniorContext.CanViewSeniorManagement || _employees is null
            || issues.Count == 0) return issues;
        var senior = await _employees.ListSeniorManagementAsync(ct);
        if (senior.Count == 0) return issues;
        var shared = await PayrollSeniorVisibility.SharedNamesAsync(_employees, ct);
        foreach (var issue in issues)
        {
            issue.Message = PayrollRunService.MaskSeniorText(issue.Message, senior, shared);
            issue.MessageEn = issue.MessageEn is null ? null
                : PayrollRunService.MaskSeniorText(issue.MessageEn, senior, shared);
            issue.Comment = issue.Comment is null ? null
                : PayrollRunService.MaskSeniorText(issue.Comment, senior, shared);
            issue.OverrideReason = issue.OverrideReason is null ? null
                : PayrollRunService.MaskSeniorText(issue.OverrideReason, senior, shared);
        }
        return issues;
    }

    /// <summary>تقنيع أسماء المحجوبين في نص تدقيق JSON عند العرض (0326).</summary>
    internal async Task MaskAuditRowsAsync(IReadOnlyList<PayrollAuditRow> rows,
        CancellationToken ct)
    {
        if (_seniorContext.CanViewSeniorManagement || _employees is null) return;
        var senior = await _employees.ListSeniorManagementAsync(ct);
        if (senior.Count == 0) return;
        var shared = await PayrollSeniorVisibility.SharedNamesAsync(_employees, ct);
        foreach (var row in rows)
            if (row.NewData is not null)
                row.NewData = PayrollRunService.MaskSeniorText(row.NewData, senior, shared);
    }

    public async Task<IReadOnlyList<PayrollAuditRow>> AuditAsync(DateTime fromUtc, DateTime toUtc,
        CancellationToken ct = default)
    {
        var rows = await _reports.AuditAsync(fromUtc, toUtc, 200, ct);
        await MaskAuditRowsAsync(rows, ct);
        return rows;
    }

    /// <summary>تدقيق ضمن نطاق فروع المستخدم: أحداث دورات فروعه فقط — المشرف العام يرى الكل.</summary>
    public async Task<IReadOnlyList<PayrollAuditRow>> AuditAsync(ActorContext actor, DateTime fromUtc,
        DateTime toUtc, CancellationToken ct = default)
    {
        await ResolveSeniorAsync(actor, ct);
        var rows = await _reports.AuditAsync(fromUtc, toUtc, 200, ct);
        await MaskAuditRowsAsync(rows, ct);
        if (actor.IsSuperAdmin) return rows;
        var allowedRunIds = (await _runs.ListAsync(ct))
            .Where(r => r.BranchId is { } b && actor.CanAccessBranch(b))
            .Select(r => r.Id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return rows.Where(r => r.RecordId is not null && allowedRunIds.Contains(r.RecordId)).ToList();
    }

    public Task<IReadOnlyList<PayrollInsuranceReportRow>> InsuranceAsync(Guid runId,
        CancellationToken ct = default) => _reports.InsuranceAsync(runId, ct);

    public Task<IReadOnlyList<PayrollTaxExemption>> ExemptionsAsync(DateOnly asOf,
        CancellationToken ct = default) => _statutory.ListTaxExemptionsAsync(asOf, ct);

    /// <summary>مصنّف Excel متعدد الأوراق: ملخص، سجل، تأمين، تكلفة صاحب العمل، استثناءات، إعفاءات.</summary>
    public async Task<string> ExportWorkbookXmlAsync(Guid runId, CancellationToken ct = default,
        ActorContext? actor = null)
    {
        await ResolveSeniorAsync(actor, ct);
        var run = await _runs.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        var totals = await _runs.GetTotalsAsync(runId, ct);
        var register = await RegisterAsync(runId, ct);
        var outputSettings = await OutputSettingsAsync(ct);
        // إجمالي السجل يشمل المحجوبين (0326) ولو غابت صفوفهم.
        var registerAll = await _reports.RegisterAsync(runId, ct,
            includeSeniorManagement: true);
        var insurance = await _reports.InsuranceAsync(runId, ct);
        var employer = await _reports.EmployerCostAsync(runId, ct);
        var issues = await MaskIssuesAsync(await _runs.ListIssuesAsync(runId, ct), ct);
        var exemptions = await _statutory.ListTaxExemptionsAsync(run.SalaryTo, ct);

        var sheets = new List<PayrollSheet>
        {
            new("Summary", new[] { "Key", "Value" }, new List<IReadOnlyList<object?>>
            {
                new object?[] { "RunId", run.Id.ToString() },
                new object?[] { "RunType", run.RunType },
                new object?[] { "Status", run.Status },
                new object?[] { "SalaryFrom", run.SalaryFrom },
                new object?[] { "SalaryTo", run.SalaryTo },
                new object?[] { "Employees", totals.EmployeeCount },
                new object?[] { "Gross", totals.GrossAmount },
                new object?[] { "Deductions", totals.DeductionsAmount },
                new object?[] { "Net", totals.NetAmount },
                new object?[] { "Issues", totals.IssueCount },
                new object?[] { "BlockingIssues", totals.BlockingIssueCount },
                new object?[] { "IncludesHiddenEmployees",
                    registerAll.Count > register.Count }
            }),
            new("Register",
                new[] { "Code", "Employee", "Branch", "Currency", "Gross", "Deductions", "Net", "Version" },
                RegisterRowsWithTotals(
                    await VisibleRegisterAsync(runId, register, outputSettings, ct),
                    registerAll, outputSettings.ShowRegisterTotals,
                    registerAll.Count > register.Count)),
            new("Insurance",
                new[]
                {
                    "Code", "Employee", "Currency", "InsuranceBase", "SocialEmployee", "SocialEmployer",
                    "HealthBase", "HealthEmployee", "HealthEmployer"
                },
                insurance.Select(row => (IReadOnlyList<object?>)new object?[]
                {
                    row.Code, row.NameAr, row.CurrencyCode, row.InsuranceBasis,
                    row.SocialEmployee, row.SocialEmployer, row.HealthBasis,
                    row.HealthEmployee, row.HealthEmployer
                }).ToList()),
            new("EmployerCost",
                new[] { "Code", "Employee", "Gross", "EmployerCost", "EmployerInsurance", "EmployerHealth" },
                employer.Select(row => (IReadOnlyList<object?>)new object?[]
                {
                    row.Code, row.NameAr, row.GrossAmount, row.EmployerCost,
                    row.EmployerInsurance, row.EmployerHealth
                }).ToList()),
            new("Exceptions",
                new[] { "Severity", "Code", "Message", "Overridden", "Reason" },
                issues.Select(issue => (IReadOnlyList<object?>)new object?[]
                {
                    issue.Severity, issue.Code, issue.Message, issue.IsOverridden, issue.OverrideReason
                }).ToList()),
            new("TaxExemptions",
                new[] { "Code", "Name", "Type", "Amount", "Percentage", "Condition", "From", "To" },
                exemptions.Select(item => (IReadOnlyList<object?>)new object?[]
                {
                    item.Code, item.NameAr, item.ExemptionType, item.Amount, item.Percentage,
                    item.ConditionExpression, item.EffectiveFrom, item.EffectiveTo
                }).ToList())
        };

        return PayrollWorkbookBuilder.BuildWorkbookXml(sheets);
    }

    public async Task<string> ExportInsuranceCsvAsync(Guid runId, CancellationToken ct = default,
        ActorContext? actor = null)
    {
        await ResolveSeniorAsync(actor, ct);
        var rows = await _reports.InsuranceAsync(runId, ct);
        var sheet = new PayrollSheet("Insurance",
            new[]
            {
                "Code", "Employee", "Currency", "InsuranceBase", "SocialEmployee", "SocialEmployer",
                "HealthBase", "HealthEmployee", "HealthEmployer"
            },
            rows.Select(row => (IReadOnlyList<object?>)new object?[]
            {
                row.Code, row.NameAr, row.CurrencyCode, row.InsuranceBasis,
                row.SocialEmployee, row.SocialEmployer, row.HealthBasis,
                row.HealthEmployee, row.HealthEmployer
            }).ToList());
        return PayrollWorkbookBuilder.BuildCsv(sheet);
    }

    /// <summary>
    /// ملف الدفع البنكي (بند 20/13.2): صافي **المتبقي** لكل موظف لم يُصرف بعد في
    /// الدورة، بكوده واسمه ومرجع تحويل حتمي — ملف فقط بلا أي تحويل بنكي مباشر
    /// (خارج النطاق). الدفعات المسجَّلة تُخصم، والصافي غير الموجب لا يظهر.
    /// يُشترط ترحيل الدورة أولاً (posted/partially_paid/paid): ملف مسودة أو محسوبة
    /// غير مرحّلة يمكن دفعه خارج القيد المحاسبي فيُدفع المرتب مرتين.
    /// </summary>
    public async Task<string> ExportBankFileCsvAsync(Guid runId, CancellationToken ct = default,
        ActorContext? actor = null)
    {
        await ResolveSeniorAsync(actor, ct);
        var run = await _runs.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (run.Status is not (PayrollRunStatuses.Posted or PayrollRunStatuses.PartiallyPaid
                or PayrollRunStatuses.Paid))
            throw new ValidationAppException("validation.payroll_bank_file_run_not_posted",
                new Dictionary<string, string> { ["status"] = run.Status });
        // ملف البنك بلا المحجوبين بلا صلاحية (0326) — صفوفهم لا تُصدَّر.
        var hiddenIds = await HiddenEmployeeIdsAsync(ct);
        var results = (await _runs.ListResultsAsync(runId, ct))
            .Where(r => !hiddenIds.Contains(r.EmployeeId)).ToList();
        var payments = await _runs.ListPaymentsAsync(runId, ct);
        var paidByEmployee = payments
            .GroupBy(payment => payment.EmployeeId)
            .ToDictionary(group => group.Key, group => group.Sum(payment => payment.Amount));

        // إعدادات السداد السارية وقت الدورة: رقم الحساب/المحفظة والطريقة والخزينة.
        // عند تعدد الإعدادات يُختار أكبر مبلغ، وعند التساوي أصغر كود طريقة.
        var settingsByEmployee = _foundation is null
            ? new Dictionary<Guid, PayrollPaymentSetting>()
            : (await _foundation.ListPaymentSettingsForEmployeesAsync(
                    results.Select(result => result.EmployeeId).ToList(), run.SalaryTo, ct))
                .GroupBy(setting => setting.EmployeeId)
                .ToDictionary(group => group.Key, group => group
                    .OrderByDescending(setting => setting.Amount ?? 0)
                    .ThenBy(setting => setting.PaymentMethodCode, StringComparer.OrdinalIgnoreCase)
                    .First());

        var rows = results
            .Select(result => (Result: result, Remaining: Math.Round(
                result.NetAmount - paidByEmployee.GetValueOrDefault(result.EmployeeId), 2,
                MidpointRounding.AwayFromZero)))
            .Where(pair => pair.Remaining > 0)
            // ترتيب الكود اليدوي (0289): المرقّم أولاً تصاعدياً، وغير المرقّم
            // أخيراً، والثانوي عند التساوي بالكود الحالي.
            .OrderBy(pair => pair.Result.ManualSortCode is null)
            .ThenBy(pair => pair.Result.ManualSortCode, NaturalStringComparer.Instance)
            .ThenBy(pair => pair.Result.EmployeeCode, StringComparer.OrdinalIgnoreCase)
            .Select(pair =>
            {
                var setting = settingsByEmployee.GetValueOrDefault(pair.Result.EmployeeId);
                var method = setting is null ? ""
                    : string.Join(" — ", new[] { setting.MethodNameAr, setting.TreasuryName }
                        .Where(part => !string.IsNullOrWhiteSpace(part)));
                return (IReadOnlyList<object?>)new object?[]
                {
                    pair.Result.EmployeeCode ?? "", pair.Result.EmployeeName ?? "",
                    pair.Remaining, pair.Result.CurrencyCode,
                    $"PAY-{runId:N}-{pair.Result.EmployeeCode}", "SALARY",
                    setting?.AccountReference ?? "",
                    string.IsNullOrWhiteSpace(method) ? setting?.PaymentMethodCode ?? "" : method
                };
            }).ToList();

        var sheet = new PayrollSheet("BankPaymentFile",
            new[] { "EmployeeCode", "EmployeeName", "Amount", "Currency", "Reference", "Purpose",
                "AccountReference", "PaymentMethod" },
            rows);
        return PayrollWorkbookBuilder.BuildCsv(sheet);
    }

    public async Task<string> ExportExemptionsCsvAsync(DateOnly asOf, CancellationToken ct = default,
        ActorContext? actor = null)
    {
        await ResolveSeniorAsync(actor, ct);
        var exemptions = await _statutory.ListTaxExemptionsAsync(asOf, ct);
        var sheet = new PayrollSheet("TaxExemptions",
            new[] { "Code", "Name", "Type", "Amount", "Percentage", "Condition", "From", "To" },
            exemptions.Select(item => (IReadOnlyList<object?>)new object?[]
            {
                item.Code, item.NameAr, item.ExemptionType, item.Amount, item.Percentage,
                item.ConditionExpression, item.EffectiveFrom, item.EffectiveTo
            }).ToList());
        return PayrollWorkbookBuilder.BuildCsv(sheet);
    }

    public async Task<string> ExportRegisterCsvAsync(Guid runId, CancellationToken ct = default,
        ActorContext? actor = null)
    {
        await ResolveSeniorAsync(actor, ct);
        var rows = await RegisterAsync(runId, ct);
        var all = await _reports.RegisterAsync(runId, ct,
            includeSeniorManagement: true);
        var outputSettings = await OutputSettingsAsync(ct);
        var includesHidden = all.Count > rows.Count;
        rows = await VisibleRegisterAsync(runId, rows, outputSettings, ct);
        var builder = new StringBuilder();
        builder.AppendLine("Code,Employee,Branch,Currency,Gross,Deductions,Net,CalculationVersion");
        foreach (var row in rows)
            builder.AppendLine(string.Join(',',
                Csv(row.Code), Csv(row.NameAr), Csv(row.BranchName ?? ""), Csv(row.CurrencyCode),
                row.GrossAmount.ToString("0.00"), row.DeductionsAmount.ToString("0.00"),
                row.NetAmount.ToString("0.00"), Csv(row.CalculationVersion)));
        // الإجمالي يشمل المحجوبين مطابقة للصرف، مع تسمية صريحة (0326).
        if (outputSettings.ShowRegisterTotals && all.Count > 0)
            builder.AppendLine(string.Join(',', "",
                Csv(includesHidden
                    ? "الإجمالي (يشمل موظفين محجوبين)" : "الإجمالي"), "", "",
                all.Sum(r => r.GrossAmount).ToString("0.00"),
                all.Sum(r => r.DeductionsAmount).ToString("0.00"),
                all.Sum(r => r.NetAmount).ToString("0.00"), ""));
        return builder.ToString();
    }

    public async Task<string> ExportPayslipCsvAsync(Guid runId, Guid employeeId,
        CancellationToken ct = default, ActorContext? actor = null)
    {
        var rows = await PayslipAsync(runId, employeeId, ct, actor);
        var builder = new StringBuilder();
        builder.AppendLine("Item,Amount,Reference");
        foreach (var row in rows)
            builder.AppendLine(string.Join(',', Csv(row.DisplayName()),
                row.Amount.ToString("0.00"), Csv(row.FormulaReference ?? "")));
        return builder.ToString();
    }

    /// <summary>صف إجماليات سجل المرتبات (0288) — يظهر/يختفي بإعداد الشاشة.</summary>
    private static List<IReadOnlyList<object?>> RegisterRowsWithTotals(
        IReadOnlyList<PayrollRegisterRow> register,
        IReadOnlyList<PayrollRegisterRow> registerAll, bool showTotals,
        bool includesHidden)
    {
        var rows = register.Select(row => (IReadOnlyList<object?>)new object?[]
        {
            row.Code, row.NameAr, row.BranchName, row.CurrencyCode,
            row.GrossAmount, row.DeductionsAmount, row.NetAmount, row.CalculationVersion
        }).ToList();
        // الإجمالي من كل الصفوف شاملاً المحجوبين، مع تسمية صريحة (0326).
        if (showTotals && registerAll.Count > 0)
            rows.Add(new object?[]
            {
                "", includesHidden
                    ? "الإجمالي (يشمل موظفين محجوبين)" : "الإجمالي", "", "",
                registerAll.Sum(r => r.GrossAmount),
                registerAll.Sum(r => r.DeductionsAmount),
                registerAll.Sum(r => r.NetAmount), ""
            });
        return rows;
    }

    private static string Csv(string value) =>
        value.Contains(',') || value.Contains('"')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
}
