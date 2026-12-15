using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// حلّ تعريفات مصادر بيانات المرتبات (payroll_data_sources) إلى المزودين المنفذين
/// عند بناء مدخلات الدورة (تشغيل + محاكاة)، وكتابة لقطات التوزيع بعد التشغيل.
/// قواعد ملزمة:
/// - مزود مجهول/مكرر أو تجميع غير معروف → مشكلة مانعة (لا صفر صامت)؛
/// - مصدر معطَّل يشير إليه متغير في صيغة نشطة يستخدمها بند → مشكلة مانعة صريحة
///   PAYROLL_SOURCE_PROVIDER_DISABLED تسمي المصدر والمزود والمتغير والصيغة
///   (لا تخطٍّ صامت)؛ أما صيغة ميتة (لا بند يستخدمها إطلاقاً) فلا تمنع الدورة —
///   والمنسق يتخطاها عند التقييم؛
/// - المحاكاة قراءة فقط: بلا لقطات ولا توزيعات؛
/// - اللقطات سجل تدقيق: كتابتها لا تُسقط الدورة أبداً (الفشل يُعاد كملاحظة تحذير).
/// </summary>
public sealed class PayrollDataProviderService
{
    public const string ProviderMissingCode = "PAYROLL_SOURCE_PROVIDER_MISSING";
    public const string ProviderDisabledCode = "PAYROLL_SOURCE_PROVIDER_DISABLED";
    public const string ProviderDuplicateCode = "PAYROLL_SOURCE_PROVIDER_DUPLICATE";
    public const string AggregationUnknownCode = "PAYROLL_SOURCE_AGGREGATION_UNKNOWN";
    public const string RuleNotAppliedCode = "PAYROLL_SOURCE_RULE_NOT_APPLIED";
    public const string SnapshotFailedCode = "PAYROLL_SOURCE_SNAPSHOT_FAILED";

    private static readonly HashSet<string> KnownAggregations = new(StringComparer.OrdinalIgnoreCase)
        { "sum", "count", "count_distinct", "avg", "min", "max" };

    private readonly IEnumerable<IPayrollDataProvider> _providers;
    private readonly IPayrollConfigurationRepository _configuration;

    public PayrollDataProviderService(IEnumerable<IPayrollDataProvider> providers,
        IPayrollConfigurationRepository configuration)
    {
        _providers = providers;
        _configuration = configuration;
    }

    /// <summary>مصادر الدورة المحملة مرة واحدة + مشاكلها المانعة + القيم المسجلة للقطات.</summary>
    public sealed class ProviderContext
    {
        public required IReadOnlyList<PayrollDataSource> Sources { get; init; }
        public required IReadOnlyList<PayrollIssueText> BlockingProblems { get; init; }
        public required IReadOnlyDictionary<string, IPayrollDataProvider> ByCode { get; init; }
        public required IReadOnlyList<PayrollDistributionRule> Rules { get; init; }
        /// <summary>قيم المزودين المقروءة أثناء الدورة: (كود المصدر، الموظف، القيمة) — أساس اللقطات.</summary>
        public List<(string SourceCode, Guid EmployeeId, decimal Value)> ReadValues { get; } = new();
    }

    /// <summary>
    /// تحميل المصادر المفعّلة وقواعد التوزيع والتحقق منها قبل أي حساب.
    /// المشاكل المانعة: مزود غير مسجل، أو مصدران مفعّلان بنفس كود المزود
    /// (متغير واحد لا يحمل قيمتين)، أو كود تجميع خارج الستة المعتمدة، أو
    /// مصدر معطَّل يشير إليه متغير في صيغة نشطة يستخدمها بند (انظر التعليق
    /// على الصنف). تُحمَّل كل المصادر (بما فيها المعطلة) لهذا الفحص فقط؛
    /// وقائمة Sources المُعادة للقراءة تظل المفعّلة وحدها.
    /// </summary>
    public async Task<ProviderContext> LoadAsync(CancellationToken ct = default)
    {
        var allSources = await _configuration.ListDataSourcesAsync(includeInactive: true, ct: ct);
        var sources = allSources.Where(x => x.IsActive).ToList();
        var rules = await _configuration.ListDistributionRulesAsync(ct);
        var byCode = _providers
            .GroupBy(p => p.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var problems = new List<PayrollIssueText>();
        var seenProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            if (!byCode.ContainsKey(source.ProviderCode))
            {
                problems.Add(new PayrollIssueText(ProviderMissingCode,
                    $"مصدر بيانات المرتبات «{source.NameAr}» يشير إلى مزود " +
                    "غير موجود في البرنامج، فتوقف حساب الدورة حتى لا يُحسب " +
                    "بصفر صامت. راجع تعريف المصدر في إعدادات المرتبات.",
                    $"Payroll data source '{source.NameAr}' points to a " +
                    "provider that does not exist in the program, so the run " +
                    "stopped instead of silently using zero. Review the source " +
                    "definition in payroll settings."));
                continue;
            }
            if (!seenProviders.Add(source.ProviderCode))
                problems.Add(new PayrollIssueText(ProviderDuplicateCode,
                    $"أكثر من مصدر بيانات مفعّل يستخدم نفس المزود، منها " +
                    $"«{source.NameAr}»، ومتغير المعادلة الواحد لا يحمل " +
                    "قيمتين، فتوقف حساب الدورة. عطّل المصدر المكرر من " +
                    "إعدادات المرتبات.",
                    "More than one active data source uses the same provider, " +
                    $"including '{source.NameAr}', and one formula variable " +
                    "cannot hold two values, so the run stopped. Disable the " +
                    "duplicate source in payroll settings."));
            if (!KnownAggregations.Contains(source.AggregationCode ?? ""))
                problems.Add(new PayrollIssueText(AggregationUnknownCode,
                    $"مصدر بيانات المرتبات «{source.NameAr}» له طريقة تجميع " +
                    "غير مدعومة، فتوقف حساب الدورة. اختر طريقة تجميع صحيحة " +
                    "من إعدادات المرتبات.",
                    $"Payroll data source '{source.NameAr}' has an unsupported " +
                    "aggregation method, so the run stopped. Choose a valid " +
                    "aggregation method in payroll settings."));
        }
        problems.AddRange(await DisabledSourceProblemsAsync(allSources, ct));
        return new ProviderContext
        {
            Sources = sources, BlockingProblems = problems, ByCode = byCode, Rules = rules
        };
    }

    /// <summary>مصدر معطَّل + صيغة نشطة تشير إلى متغيره + بند يستخدم الصيغة
    /// (بأي إصدار — الفعالية في الفترة يفصل فيها المنسق عند التقييم، فصيغة
    /// لا يستخدمها أي بند إطلاقاً لا تمنع) → مشكلة مانعة صريحة تسمي الأربعة.</summary>
    private async Task<IReadOnlyList<PayrollIssueText>> DisabledSourceProblemsAsync(
        IReadOnlyList<PayrollDataSource> allSources, CancellationToken ct)
    {
        var disabled = allSources.Where(x => !x.IsActive).ToList();
        if (disabled.Count == 0) return Array.Empty<PayrollIssueText>();
        var formulas = await _configuration.ListFormulasAsync(ct);
        if (formulas.Count == 0) return Array.Empty<PayrollIssueText>();
        var usedFormulaCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in await _configuration.ListItemsAsync(includeInactive: true, ct: ct))
            foreach (var version in await _configuration.ListItemVersionsAsync(item.Id, ct))
                if (!string.IsNullOrWhiteSpace(version.FormulaCode))
                    usedFormulaCodes.Add(version.FormulaCode);
        var problems = new List<PayrollIssueText>();
        // متغيّر يوفّره مصدر **نشط** آخر ⇒ تعطيل مصدر قديم لنفس المتغيّر ليس خطأ:
        // القيمة تأتي من النشط، ومنع الدورة كلها هنا كان يمنع أي تشغيل لمجرد وجود
        // مصدر تاريخي معطَّل لنفس المزود (إصلاح 2026-12-05).
        var activeVariables = allSources
            .Where(x => x.IsActive)
            .Select(x => PayrollProviderCatalog.VariableNameFor(x.ProviderCode))
            .Where(v => v is not null)
            .Select(v => v!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var source in disabled)
        {
            var variable = PayrollProviderCatalog.VariableNameFor(source.ProviderCode);
            if (variable is null || activeVariables.Contains(variable)) continue;
            foreach (var formula in formulas)
            {
                if (!usedFormulaCodes.Contains(formula.Code)) continue;
                if (!PayrollFormulaService.ReferencedNames(formula.Expression)
                        .Contains(variable, StringComparer.OrdinalIgnoreCase)) continue;
                problems.Add(new PayrollIssueText(ProviderDisabledCode,
                    $"مصدر بيانات المرتبات «{source.NameAr}» معطّل، لكن " +
                    $"معادلة «{formula.NameAr}» التي يستخدمها بند مرتبات " +
                    "ما زالت تشير إلى قيمته، فتوقف حساب الدورة. فعّل المصدر " +
                    "أو احذف المتغير من المعادلة.",
                    $"Payroll data source '{source.NameAr}' is disabled, but " +
                    $"the formula '{formula.NameAr}' used by a payroll item " +
                    "still references its value, so the run stopped. Enable " +
                    "the source or remove the variable from the formula."));
            }
        }
        return problems;
    }

    /// <summary>
    /// حلّ كل المصادر لموظف واحد داخل نافذة المتغيرات: اسم متغير المعادلة ← القيمة.
    /// تُستدعى بعد BuildInputs وقبل تقييم البنود، فتدخل القيم في Inputs مباشرة
    /// (ومدقق المعادلات يقبلها لأنها من مفاتيح Inputs — كما يفعل POLICY_*).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, decimal>> ResolveForEmployeeAsync(
        ProviderContext context, Guid employeeId, Guid? branchId,
        DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var values = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in context.Sources)
        {
            if (!context.ByCode.TryGetValue(source.ProviderCode, out var provider)) continue;
            var value = await provider.ReadAsync(new PayrollProviderQuery(
                employeeId, branchId, from, to, source), ct);
            values[provider.VariableName] = value;
            context.ReadValues.Add((source.Code, employeeId, value));
        }
        return values;
    }

    /// <summary>
    /// كتابة اللقطات والتوزيعات بعد حساب الدورة (تشغيل فقط — لا تُستدعى في المحاكاة).
    /// لكل مصدر قُرئ في الدورة: لقطة واحدة (data_source_id + الفترة + مرجع الدورة)
    /// + صف توزيع واحد لكل موظف بقيمته. التوزيع مباشر دائماً (direct) لأن قيمة
    /// المزود منسوبة أصلاً لموظف بعينه — لا حركة مشتركة هنا توزَّع.
    /// مطابقة القاعدة: قاعدة مفعّلة كودها يساوي كود المصدر (جدول القواعد بلا
    /// رابط مصدر — هذه المطابقة الوحيدة الحتمية المتاحة بلا ميجريشن).
    /// - قاعدة مطابقة بطريقة direct ← rule_version = "v{version}"؛
    /// - بلا قاعدة مطابقة ← rule_version فارغ وتوزيع مباشر؛
    /// - قاعدة مطابقة بطريقة غير مباشرة ← لا تُطبَّق (لا حركة مشتركة لتوزّعها)
    ///   وتُعاد كتحذير في القائمة (المتصل يسجله ملاحظة PAYROLL_SOURCE_RULE_NOT_APPLIED).
    /// إعادة حساب الدورة نفسها لا تكرر شيئاً: لقطة موجودة بنفس المرجع تُعاد
    /// استخدامها، وصفوف توزيع موجودة عليها تمنع إعادة الإدراج — بلا DELETE.
    /// </summary>
    public async Task<IReadOnlyList<PayrollIssueText>> WriteSnapshotsAsync(ProviderContext context,
        Guid runId, DateOnly periodFrom, DateOnly periodTo, DateTime? cutoffAt,
        CancellationToken ct = default)
    {
        var warnings = new List<PayrollIssueText>();
        var reference = runId.ToString();
        var cutoff = cutoffAt ?? DateTime.UtcNow;
        foreach (var source in context.Sources)
        {
            var read = context.ReadValues.Where(x =>
                string.Equals(x.SourceCode, source.Code, StringComparison.OrdinalIgnoreCase)).ToList();
            if (read.Count == 0) continue;
            var snapshot = await _configuration.FindSourceSnapshotAsync(
                source.Id, periodFrom, periodTo, reference, ct)
                ?? await CreateSnapshotAsync(source, periodFrom, periodTo, cutoff, reference, ct);
            if (await _configuration.CountSourceAllocationsAsync(snapshot.Id, ct) > 0) continue;

            string? ruleVersion = null;
            var rule = context.Rules.FirstOrDefault(r => r.IsActive &&
                string.Equals(r.Code, source.Code, StringComparison.OrdinalIgnoreCase));
            if (rule is not null && string.Equals(rule.Method, PayrollDistributionMethods.Direct,
                    StringComparison.OrdinalIgnoreCase))
                ruleVersion = "v" + rule.Version;
            else if (rule is not null)
                warnings.Add(new PayrollIssueText(RuleNotAppliedCode,
                    $"قاعدة توزيع مصدر البيانات «{source.NameAr}» ليست " +
                    "توزيعاً مباشراً، فلم تُطبَّق لأن قيم المصدر منسوبة " +
                    "أصلاً لكل موظف بعينه. راجع قاعدة التوزيع إن لم يكن " +
                    "ذلك مقصوداً.",
                    $"The distribution rule for data source '{source.NameAr}' " +
                    "is not direct distribution, so it was not applied because " +
                    "the source values already belong to one employee each. " +
                    "Review the distribution rule if that was not intended."));

            var allocations = read.Select(x => new PayrollSourceAllocation
            {
                Id = Guid.NewGuid(), SourceSnapshotId = snapshot.Id, EmployeeId = x.EmployeeId,
                AllocationMethod = PayrollDistributionMethods.Direct, SourceValue = x.Value,
                AllocatedValue = x.Value, AllocationPercent = null, RuleVersion = ruleVersion
            }).ToList();
            await _configuration.CreateSourceAllocationsAsync(snapshot.Id, allocations, ct);
        }
        // تنبيهات قرأها المزود أثناء الدورة (مثل شفت مفتوح — 0291): تُعاد مع
        // تنبيهات اللقطات فيسجلها المتصل ملاحظة بكودها. المزود الذي لا ينفّذ
        // IPayrollDataProviderNotes لا يتغير سلوكه إطلاقاً.
        foreach (var noted in context.ByCode.Values.OfType<IPayrollDataProviderNotes>())
            warnings.AddRange(noted.DrainNotes());
        return warnings;
    }

    private async Task<PayrollSourceSnapshot> CreateSnapshotAsync(PayrollDataSource source,
        DateOnly periodFrom, DateOnly periodTo, DateTime cutoff, string reference,
        CancellationToken ct)
    {
        var snapshot = new PayrollSourceSnapshot
        {
            Id = Guid.NewGuid(), DataSourceId = source.Id, CutoffAt = cutoff,
            PeriodFrom = periodFrom, PeriodTo = periodTo, SourceReference = reference
        };
        snapshot.Id = await _configuration.CreateSourceSnapshotAsync(snapshot, ct);
        return snapshot;
    }
}
