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

    public PayrollReportingService(IPayrollReportingRepository reports, IPayrollRunRepository runs,
        IPayrollStatutoryRepository statutory,
        IPayrollValidationRepository? validation = null,
        IEnumerable<IPayrollDataProvider>? providers = null,
        IPayrollCommissionRepository? commissions = null,
        IPayrollFoundationRepository? foundation = null)
    {
        _reports = reports;
        _runs = runs;
        _statutory = statutory;
        _validation = validation;
        _providers = providers;
        _commissions = commissions;
        _foundation = foundation;
    }

    private async Task<PayrollOutputSettings> OutputSettingsAsync(CancellationToken ct) =>
        _validation is null
            ? new PayrollOutputSettings()
            : await _validation.GetOutputSettingsAsync(ct);

    public Task<IReadOnlyList<PayrollRegisterRow>> RegisterAsync(Guid runId, CancellationToken ct = default) =>
        _reports.RegisterAsync(runId, ct);

    /// <summary>
    /// قسيمة بأسماء البنود (0288)؛ وعند تفعيل تجميع بنود الحضور من
    /// الشاشة تُجمَّع البنود المختارة في سطر واحد باسم مضبوط من الشاشة
    /// بمجموع مبالغها — بلا أي تغيير في النتيجة المحفوظة. سطور الأسس
    /// المعلوماتية (تكلفة صاحب العمل ووعاء التأمين الصحي) مخفية من
    /// القسيمة في كل مواضع عرضها للموظف — تقارير وطباعة/PDF وتصدير —
    /// وتبقى في الحساب وتفصيل النتيجة؛ الصافي لا يتغير.
    /// </summary>
    public async Task<IReadOnlyList<PayrollPayslipRow>> PayslipAsync(Guid runId,
        Guid employeeId, CancellationToken ct = default)
    {
        var rows = PayrollResultDetailDisplay.FilterPayslipLines(
            await _reports.PayslipAsync(runId, employeeId, ct));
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

    public Task<IReadOnlyList<PayrollRunIssue>> ExceptionsAsync(Guid runId, CancellationToken ct = default) =>
        _runs.ListIssuesAsync(runId, ct);

    public Task<IReadOnlyList<PayrollAuditRow>> AuditAsync(DateTime fromUtc, DateTime toUtc,
        CancellationToken ct = default) => _reports.AuditAsync(fromUtc, toUtc, 200, ct);

    /// <summary>تدقيق ضمن نطاق فروع المستخدم: أحداث دورات فروعه فقط — المشرف العام يرى الكل.</summary>
    public async Task<IReadOnlyList<PayrollAuditRow>> AuditAsync(ActorContext actor, DateTime fromUtc,
        DateTime toUtc, CancellationToken ct = default)
    {
        var rows = await _reports.AuditAsync(fromUtc, toUtc, 200, ct);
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
    public async Task<string> ExportWorkbookXmlAsync(Guid runId, CancellationToken ct = default)
    {
        var run = await _runs.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        var totals = await _runs.GetTotalsAsync(runId, ct);
        var register = await _reports.RegisterAsync(runId, ct);
        var insurance = await _reports.InsuranceAsync(runId, ct);
        var employer = await _reports.EmployerCostAsync(runId, ct);
        var issues = await _runs.ListIssuesAsync(runId, ct);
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
                new object?[] { "BlockingIssues", totals.BlockingIssueCount }
            }),
            new("Register",
                new[] { "Code", "Employee", "Branch", "Currency", "Gross", "Deductions", "Net", "Version" },
                RegisterRowsWithTotals(register,
                    (await OutputSettingsAsync(ct)).ShowRegisterTotals)),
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

    public async Task<string> ExportInsuranceCsvAsync(Guid runId, CancellationToken ct = default)
    {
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
    public async Task<string> ExportBankFileCsvAsync(Guid runId, CancellationToken ct = default)
    {
        var run = await _runs.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (run.Status is not (PayrollRunStatuses.Posted or PayrollRunStatuses.PartiallyPaid
                or PayrollRunStatuses.Paid))
            throw new ValidationAppException("validation.payroll_bank_file_run_not_posted",
                new Dictionary<string, string> { ["status"] = run.Status });
        var results = await _runs.ListResultsAsync(runId, ct);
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

    public async Task<string> ExportExemptionsCsvAsync(DateOnly asOf, CancellationToken ct = default)
    {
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

    public async Task<string> ExportRegisterCsvAsync(Guid runId, CancellationToken ct = default)
    {
        var rows = await _reports.RegisterAsync(runId, ct);
        var builder = new StringBuilder();
        builder.AppendLine("Code,Employee,Branch,Currency,Gross,Deductions,Net,CalculationVersion");
        foreach (var row in rows)
            builder.AppendLine(string.Join(',',
                Csv(row.Code), Csv(row.NameAr), Csv(row.BranchName ?? ""), Csv(row.CurrencyCode),
                row.GrossAmount.ToString("0.00"), row.DeductionsAmount.ToString("0.00"),
                row.NetAmount.ToString("0.00"), Csv(row.CalculationVersion)));
        if ((await OutputSettingsAsync(ct)).ShowRegisterTotals && rows.Count > 0)
            builder.AppendLine(string.Join(',', "", Csv("الإجمالي"), "", "",
                rows.Sum(r => r.GrossAmount).ToString("0.00"),
                rows.Sum(r => r.DeductionsAmount).ToString("0.00"),
                rows.Sum(r => r.NetAmount).ToString("0.00"), ""));
        return builder.ToString();
    }

    public async Task<string> ExportPayslipCsvAsync(Guid runId, Guid employeeId, CancellationToken ct = default)
    {
        var rows = await PayslipAsync(runId, employeeId, ct);
        var builder = new StringBuilder();
        builder.AppendLine("Item,Amount,Reference");
        foreach (var row in rows)
            builder.AppendLine(string.Join(',', Csv(row.DisplayName()),
                row.Amount.ToString("0.00"), Csv(row.FormulaReference ?? "")));
        return builder.ToString();
    }

    /// <summary>صف إجماليات سجل المرتبات (0288) — يظهر/يختفي بإعداد الشاشة.</summary>
    private static List<IReadOnlyList<object?>> RegisterRowsWithTotals(
        IReadOnlyList<PayrollRegisterRow> register, bool showTotals)
    {
        var rows = register.Select(row => (IReadOnlyList<object?>)new object?[]
        {
            row.Code, row.NameAr, row.BranchName, row.CurrencyCode,
            row.GrossAmount, row.DeductionsAmount, row.NetAmount, row.CalculationVersion
        }).ToList();
        if (showTotals && register.Count > 0)
            rows.Add(new object?[]
            {
                "", "الإجمالي", "", "",
                register.Sum(r => r.GrossAmount), register.Sum(r => r.DeductionsAmount),
                register.Sum(r => r.NetAmount), ""
            });
        return rows;
    }

    private static string Csv(string value) =>
        value.Contains(',') || value.Contains('"')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
}
