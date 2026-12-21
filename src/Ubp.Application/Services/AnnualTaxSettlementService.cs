using System.Globalization;
using Ubp.Core;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>صف في ملخص التسوية الضريبية السنوية: رصيد ضريبي واحد (موظف + نطاق + سياسة + معاملة).</summary>
public sealed class AnnualTaxSettlementRow
{
    public Guid EmployeeId { get; init; }
    public string EmployeeCode { get; init; } = "";
    /// <summary>الكود اليدوي لترتيب الموظف في الكشوف (0289).</summary>
    public string? ManualSortCode { get; init; }
    public string EmployeeName { get; init; } = "";
    public Guid? BranchId { get; init; }
    public string BranchName { get; init; } = "";
    public string ScopeType { get; init; } = PayrollTaxScopes.Company;
    public string PolicyCode { get; init; } = "";
    public string TreatmentCode { get; init; } = "";
    public string TreatmentName { get; init; } = "";
    public decimal TaxableIncomeYtd { get; init; }
    public decimal TaxDueYtd { get; init; }
    public decimal TaxWithheldYtd { get; init; }
    public decimal CreditBalance { get; init; }
    /// <summary>
    /// مبلغ التسوية = المستحق − المخصوم. موجب = على الموظف، سالب = رصيد دائن له، صفر = مسوَّى.
    /// الرصيد الدائن (CreditBalance) لا يُطرح مرة أخرى: هو نفسه فائض الخصم فوق المستحق
    /// الذي يجعل الفرق سالباً أصلاً (المحرك: raw = due − withheld − credit).
    /// </summary>
    public decimal Difference { get; init; }
    /// <summary>SETTLED | OWES | CREDIT.</summary>
    public string Status => Difference == 0 ? "SETTLED" : Difference > 0 ? "OWES" : "CREDIT";
}

/// <summary>سجل تسجيل التسوية السنوية كما يظهر في تدقيق المرتبات (أحدث قيد للسنة).</summary>
public sealed class AnnualTaxSettlementRecordInfo
{
    public DateTimeOffset RecordedAt { get; init; }
    public string? RecordedBy { get; init; }
    public Guid? RecordedByUserId { get; init; }
}

/// <summary>ملخص التسوية الضريبية السنوية لسنة ضريبية (مع إجماليات وحالة التسجيل).</summary>
public sealed class AnnualTaxSettlementSummary
{
    public int TaxYear { get; init; }
    public Guid TaxPeriodId { get; init; }
    public Guid? BranchId { get; init; }
    public IReadOnlyList<AnnualTaxSettlementRow> Rows { get; init; } = Array.Empty<AnnualTaxSettlementRow>();
    public int EmployeeCount { get; init; }
    public decimal TotalTaxable { get; init; }
    public decimal TotalDue { get; init; }
    public decimal TotalWithheld { get; init; }
    public decimal TotalDifference { get; init; }
    public int SettledCount { get; init; }
    public int OwesCount { get; init; }
    public int CreditCount { get; init; }
    public AnnualTaxSettlementRecordInfo? Recorded { get; init; }
}

/// <summary>
/// التسوية الضريبية السنوية (يناير / نموذج 9): ملخص سنة ضريبية كاملة من الأرصدة
/// الضريبية التراكمية السنوية، مع تصدير CSV وتسجيل التسوية.
/// <list type="bullet">
/// <item>الفترة السنوية تُشتق من <see cref="PayrollStatutoryRepository.TaxPeriodId"/>
///   بتاريخ داخل السنة (1 يناير) — نفس اشتقاق المحرك بعد توحيده على السنة؛ لا اشتقاق
///   شهري ولا سنة/شهر مكتوبين يدوياً هنا.</item>
/// <item>تسجيل التسوية لا ينشئ جدولاً جديداً ولا يمسّ الأرصدة: قيد تدقيق واحد للسنة
///   عبر <see cref="PayrollAuditWriter"/> (جدول payroll_annual_tax_settlement في
///   سجل التدقيق) يحمل لقطة الأرقام كاملة؛ الحالة تُقرأ من السجل نفسه.</item>
/// <item>تصدير نموذج 9 الرسمي متابعة لاحقة: تفاصيله غير متوفرة في مادة البحث، فلا
///   يُختلق تخطيط له — الحساب والملخص وCSV هنا، والنموذج الرسمي لاحقاً.</item>
/// </list>
/// </summary>
public sealed class AnnualTaxSettlementService
{
    /// <summary>اسم جدول التدقيق الذي تُسجَّل فيه التسوية (بعد بادئة payroll_ من الكاتب).</summary>
    public const string AuditTableName = "payroll_annual_tax_settlement";

    private readonly IPayrollStatutoryRepository _statutory;
    private readonly PayrollEmployeeProfileService _profiles;
    private readonly PayrollAuditWriter _auditWriter;
    private readonly IAuditRepository _auditRepository;
    private readonly PermissionService _permissions;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly SeniorVisibilityContext? _seniorContext;

    public AnnualTaxSettlementService(IPayrollStatutoryRepository statutory,
        PayrollEmployeeProfileService profiles, PayrollAuditWriter auditWriter,
        IAuditRepository auditRepository, PermissionService permissions,
        SeniorVisibilityGuard? seniorGuard = null,
        SeniorVisibilityContext? seniorContext = null)
    {
        _statutory = statutory;
        _profiles = profiles;
        _auditWriter = auditWriter;
        _auditRepository = auditRepository;
        _permissions = permissions;
        _seniorGuard = seniorGuard; _seniorContext = seniorContext;
    }

    /// <summary>
    /// معرّف الفترة الضريبية السنوية للسنة: نفس اشتقاق المحرك
    /// (<see cref="PayrollStatutoryRepository.TaxPeriodId"/>) بتاريخ داخل السنة.
    /// بعد توحيد الفترة على السنة يتجاهل الاشتقاق الشهر، فـ 1 يناير يمثل السنة كلها.
    /// </summary>
    public static Guid AnnualTaxPeriodId(int taxYear) =>
        PayrollStatutoryRepository.TaxPeriodId(new DateOnly(taxYear, 1, 1));

    /// <summary>ملخص التسوية لسنة ضريبية: كل الأرصدة السنوية (مع فلتر فرع اختياري على فرع الموظف).</summary>
    public async Task<AnnualTaxSettlementSummary> GetSummaryAsync(int taxYear, Guid? branchId,
        ActorContext actor, CancellationToken ct = default)
    {
        if (taxYear <= 0)
            throw new ArgumentOutOfRangeException(nameof(taxYear), "Tax year must be a positive year.");
        if (actor is null) throw new ArgumentNullException(nameof(actor));
        // صفوف المحجوبين غائبة وإجماليات الملخص من المعروض (0326).
        await PayrollSeniorVisibility.ResolveAsync(_seniorGuard, _seniorContext, actor, ct);
        var periodId = AnnualTaxPeriodId(taxYear);
        var balances = await _statutory.ListTaxBalancesForPeriodAsync(periodId, branchId, ct);
        var profiles = (await _profiles.ListAsync(null, null, ct))
            .ToDictionary(p => p.EmployeeId);
        var policies = (await _statutory.ListTaxPoliciesAsync(ct))
            .ToDictionary(p => p.Id, p => p.Code);
        var treatments = (await _statutory.ListTaxTreatmentsAsync(includeInactive: true, ct))
            .ToDictionary(t => t.Id);

        var rows = balances
            .Select(balance =>
            {
                profiles.TryGetValue(balance.EmployeeId, out var profile);
                treatments.TryGetValue(balance.TreatmentId ?? Guid.Empty, out var treatment);
                var difference = decimal.Round(balance.TaxDueYtd - balance.TaxWithheldYtd, 2,
                    MidpointRounding.AwayFromZero);
                return new AnnualTaxSettlementRow
                {
                    EmployeeId = balance.EmployeeId,
                    EmployeeCode = profile?.Code ?? "",
                    ManualSortCode = profile?.ManualSortCode,
                    EmployeeName = profile?.NameAr ?? balance.EmployeeId.ToString(),
                    BranchId = profile?.BranchId,
                    BranchName = profile?.BranchName ?? "",
                    ScopeType = balance.ScopeType,
                    PolicyCode = balance.PolicyId is { } policyId
                        && policies.TryGetValue(policyId, out var policyCode) ? policyCode : "",
                    TreatmentCode = treatment?.Code ?? "",
                    TreatmentName = treatment?.NameAr ?? "",
                    TaxableIncomeYtd = balance.TaxableIncomeYtd,
                    TaxDueYtd = balance.TaxDueYtd,
                    TaxWithheldYtd = balance.TaxWithheldYtd,
                    CreditBalance = balance.CreditBalance,
                    Difference = difference
                };
            })
            // نطاق الفروع: «كل الفروع» تعني كل فروع المستخدم المصرح بها فقط (غير المشرف).
            .Where(row => branchId is not null || actor.IsSuperAdmin || actor.IsAdmin
                || row.BranchId is null || actor.CanAccessBranch(row.BranchId.Value))
            // ترتيب الكود اليدوي (0289): المرقّم أولاً، وغير المرقّم أخيراً.
            .OrderBy(row => row.ManualSortCode is null)
            .ThenBy(row => row.ManualSortCode, NaturalStringComparer.Instance)
            .ThenBy(row => row.EmployeeCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.EmployeeName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.ScopeType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.PolicyCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.TreatmentCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var recorded = await GetRecordedAsync(taxYear, actor, ct);
        return new AnnualTaxSettlementSummary
        {
            TaxYear = taxYear,
            TaxPeriodId = periodId,
            BranchId = branchId,
            Rows = rows,
            EmployeeCount = rows.Select(r => r.EmployeeId).Distinct().Count(),
            TotalTaxable = rows.Sum(r => r.TaxableIncomeYtd),
            TotalDue = rows.Sum(r => r.TaxDueYtd),
            TotalWithheld = rows.Sum(r => r.TaxWithheldYtd),
            TotalDifference = rows.Sum(r => r.Difference),
            SettledCount = rows.Count(r => r.Difference == 0),
            OwesCount = rows.Count(r => r.Difference > 0),
            CreditCount = rows.Count(r => r.Difference < 0),
            Recorded = recorded
        };
    }

    /// <summary>
    /// تسجيل تسوية السنة: إعادة حساب الأرقام الحية أولاً، ثم قيد تدقيق واحد للسنة
    /// يحمل اللقطة كاملة (بلا تعديل على الأرصدة وبلا حذف). إعادة التسجيل مسموحة:
    /// القيد الأحدث في سجل التدقيق هو الحالة السارية.
    /// </summary>
    public async Task<AnnualTaxSettlementSummary> RecordSettlementAsync(int taxYear, Guid? branchId,
        ActorContext actor, CancellationToken ct = default)
    {
        var summary = await GetSummaryAsync(taxYear, branchId, actor, ct);
        var snapshot = new
        {
            tax_year = summary.TaxYear,
            tax_period_id = summary.TaxPeriodId,
            branch_id = summary.BranchId,
            employee_count = summary.EmployeeCount,
            row_count = summary.Rows.Count,
            total_taxable_income_ytd = summary.TotalTaxable,
            total_tax_due_ytd = summary.TotalDue,
            total_tax_withheld_ytd = summary.TotalWithheld,
            total_difference = summary.TotalDifference,
            settled_count = summary.SettledCount,
            owes_count = summary.OwesCount,
            credit_count = summary.CreditCount,
            rows = summary.Rows.Select(row => new
            {
                employee_id = row.EmployeeId,
                employee_code = row.EmployeeCode,
                employee_name = row.EmployeeName,
                branch_name = row.BranchName,
                scope_type = row.ScopeType,
                policy_code = row.PolicyCode,
                treatment_code = row.TreatmentCode,
                taxable_income_ytd = row.TaxableIncomeYtd,
                tax_due_ytd = row.TaxDueYtd,
                tax_withheld_ytd = row.TaxWithheldYtd,
                credit_balance = row.CreditBalance,
                difference = row.Difference,
                status = row.Status
            }).ToList()
        };
        await _auditWriter.WriteAsync(actor, "annual_tax_settlement",
            taxYear.ToString("D4", CultureInfo.InvariantCulture), "CALCULATE", null, snapshot, ct);
        return await GetSummaryAsync(taxYear, branchId, actor, ct);
    }

    /// <summary>تصدير CSV لملخص السنة — نفس نمط PayrollReportingService (PayrollWorkbookBuilder).</summary>
    public async Task<string> ExportCsvAsync(int taxYear, Guid? branchId, ActorContext actor,
        CancellationToken ct = default)
    {
        var summary = await GetSummaryAsync(taxYear, branchId, actor, ct);
        var sheet = new PayrollSheet("AnnualTaxSettlement",
            new[]
            {
                "EmployeeCode", "EmployeeName", "Branch", "Scope", "Policy", "Treatment",
                "TaxableIncomeYtd", "TaxDueYtd", "TaxWithheldYtd", "CreditBalance", "Difference", "Status"
            },
            summary.Rows.Select(row => (IReadOnlyList<object?>)new object?[]
            {
                row.EmployeeCode, row.EmployeeName, row.BranchName, row.ScopeType,
                row.PolicyCode, string.IsNullOrWhiteSpace(row.TreatmentCode)
                    ? row.TreatmentName
                    : $"{row.TreatmentCode} — {row.TreatmentName}",
                row.TaxableIncomeYtd, row.TaxDueYtd, row.TaxWithheldYtd, row.CreditBalance,
                row.Difference, row.Status
            }).ToList());
        return PayrollWorkbookBuilder.BuildCsv(sheet);
    }

    /// <summary>
    /// أحدث قيد تسجيل للسنة من سجل التدقيق (ترتيب تنازلي فيعيد الأحدث أولاً).
    /// قراءة التدقيق قد تكون أضيق نطاقاً من الشاشة (فرع مسجَّل بلا فرع حالي مثلاً):
    /// عندها يُعامل كغير مسجَّل بدل فشل الملخص كله.
    /// </summary>
    private async Task<AnnualTaxSettlementRecordInfo?> GetRecordedAsync(int taxYear, ActorContext actor,
        CancellationToken ct)
    {
        try
        {
            var scope = await _permissions.GetScopeAsync(actor, ScreenCodes.PayrollReports,
                ActionCodes.View, ct);
            if (scope < 0) return null;
            var recordId = taxYear.ToString("D4", CultureInfo.InvariantCulture);
            var filter = new AuditFilter { TableName = AuditTableName, Action = AuditActions.Insert };
            KeysetPage<AuditEntry> page;
            var pages = 0;
            do
            {
                page = await _auditRepository.ListAsync(filter, scope, actor.UserId,
                    actor.AllowedBranchIds, actor.IsAdmin, 25, ct);
                var entry = page.Items.FirstOrDefault(item =>
                    string.Equals(item.RecordId, recordId, StringComparison.Ordinal));
                if (entry is not null)
                    return new AnnualTaxSettlementRecordInfo
                    {
                        RecordedAt = entry.CreatedAt,
                        RecordedBy = entry.Username,
                        RecordedByUserId = entry.UserId
                    };
                filter.BeforeId = page.NextBeforeId;
                pages++;
            }
            while (page.HasMore && pages < 10);
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
