using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>نتيجة عمولة موظف في دورة: المحتسب والمعلّق بأسبابه (للملاحظات).</summary>
public sealed record PayrollCommissionResult(
    decimal Amount, int IncludedCount,
    int HeldUnlistedCount, decimal HeldUnlistedRevenue,
    int HeldUncollectedCount, decimal HeldUncollectedAmount,
    /// <summary>(0299) المبالغ موزعة على بنود المرتبات المستهدفة؛ المجموع فيها = Amount.</summary>
    IReadOnlyDictionary<Guid, decimal>? AmountsByItem = null,
    int OldHeldCount = 0, decimal OldHeldAmount = 0m);

/// <summary>
/// محرك عمولات التنفيذ (0287 + 0290) — يعمل داخل حساب الدورة فقط عند تفعيله
/// من الشاشة واختيار بند مرتبات وتفعيله للموظف:
/// 1) المرشحون سطور التنفيذ الفعلي المرحَّلة المنسوبة للموظف داخل نافذة
///    متغيرات الدورة فقط (نفس شروط مزوّد التنفيذ): لا سطر قبل بداية النافذة
///    ولا بعد نهايتها، فلا يُصرف رصيد معلّق من فترة سابقة داخل دورة لاحقة،
///    والمعلّق داخل الفترة يتحرر عند تحقق شرطه؛
/// 2) حسم القاعدة (0290): قاعدة الصنف الفعالة تتغلب على قاعدة التصنيف،
///    وقاعدة التصنيف لا تُطبَّق على تنفيذ سابق لتاريخ سريانها (منع الإفراج
///    الرجعي)، والنسب الأخص أولاً: استثناء الموظف على الصنف ثم على التصنيف
///    ثم قيم القاعدة؛
/// 3) بلا قاعدة مفعّلة: العمولة معلّقة (held_unlisted) بكمية وإيراد ظاهرين
///    في قائمة التبليغ — لا صفر صامت — وتُحسم بإدراج الصنف أو التصنيف في
///    القواعد أو باستبعاد صريح (قاعدة مستبعدة أو استبعاد يدوي)؛
/// 4) إيقاف غير المحصّل (إن فُعِّل): حجز متبقيه فوق السماح تُعلَّق عمولته
///    بمبلغها المحسوب على إجمالي قيمة السطر، وتُفرج في أول دورة بعد
///    اكتمال التحصيل؛
/// 5) المحتسب يُكتب في الدفتر مرتبطاً بالدورة (صف فريد لكل سطر تنفيذ فلا
///    حساب مزدوج أبداً، وإعادة حساب الدورة نفسها تعيد تقييم صفوفها فقط)
///    مع صورة القاعدة: نطاقها (صنف/تصنيف) ومعرّفها وتصنيف الصنف.
/// </summary>
public sealed class PayrollCommissionEngine
{
    private readonly IPayrollCommissionRepository _repo;
    private PayrollCommissionSettings? _settings;
    private IReadOnlyList<PayrollCommissionItemRule>? _rules;
    private IReadOnlyList<PayrollCommissionEmployeeException>? _exceptions;
    private IReadOnlyList<PayrollCommissionCategoryRule>? _categoryRules;
    private IReadOnlyList<PayrollCommissionEmployeeCategoryException>? _categoryExceptions;
    private IReadOnlySet<Guid>? _ignoreProfitItems;

    public PayrollCommissionEngine(IPayrollCommissionRepository repo) => _repo = repo;

    /// <summary>الإعدادات (مخبأة لعمر الخدمة المحدود النطاق = طلب/دورة واحدة).</summary>
    public async Task<PayrollCommissionSettings> SettingsAsync(
        CancellationToken ct = default) =>
        _settings ??= await _repo.GetSettingsAsync(ct);

    /// <summary>
    /// كل بنود مرتبات العمولة: البند العام وبنود القواعد المستهدفة
    /// المفعّلة — تفعيل أي منها في ملف الموظف يكفي لدخول عمولته (0300).
    /// </summary>
    public async Task<IReadOnlySet<Guid>> ItemIdsAsync(CancellationToken ct = default)
    {
        var settings = await SettingsAsync(ct);
        if (!settings.IsEnabled || settings.PayrollItemId is null)
            return new HashSet<Guid>();
        await LoadRulesAsync(ct);
        var ids = new HashSet<Guid> { settings.PayrollItemId.Value };
        foreach (var rule in _rules!.Where(r => r.IsActive && r.PayrollItemId is not null))
            ids.Add(rule.PayrollItemId!.Value);
        foreach (var rule in _categoryRules!.Where(r => r.IsActive && r.PayrollItemId is not null))
            ids.Add(rule.PayrollItemId!.Value);
        return ids;
    }

    private async Task LoadRulesAsync(CancellationToken ct)
    {
        // علم «تجاهل نسبة ربح الصنف» يُقرأ في كل حساب (لا يُخزَّن): المحرك
        // مسجَّل Scoped فيبقى حياً مع جلسة المستخدم، والعلم يُضبط من شاشة
        // بنود المرتبات، فالتخزين كان يُبقي قيمة قديمة فلا يظهر أثره (0302).
        _ignoreProfitItems = await _repo.IgnoreProfitItemIdsAsync(ct);
        _rules ??= await _repo.ListRulesAsync(ct);
        _exceptions ??= await _repo.ListExceptionsAsync(ct);
        _categoryRules ??= await _repo.ListCategoryRulesAsync(ct);
        _categoryExceptions ??= await _repo.ListCategoryExceptionsAsync(ct);
    }

    /// <summary>
    /// عمولة موظف في دورة وكتابة دفترها. بلا تفعيل أو بلا بند مختار ترجع
    /// صفراً بلا أي كتابة — السلوك القائم كما هو تماماً.
    /// </summary>
    public async Task<PayrollCommissionResult> CalculateForRunAsync(
        Guid runId, Guid employeeId, Guid? branchId,
        DateOnly variablesFrom, DateOnly variablesTo, CancellationToken ct = default)
    {
        var settings = await SettingsAsync(ct);
        if (!settings.IsEnabled || settings.PayrollItemId is null)
            return new PayrollCommissionResult(0m, 0, 0, 0m, 0, 0m);
        await LoadRulesAsync(ct);
        var candidates = await _repo.ListCandidatesAsync(employeeId, branchId,
            variablesFrom, variablesTo, runId, settings.RevenueBasis, ct);

        var amount = 0m;
        var includedEntries = new List<PayrollCommissionEntry>();
        var included = 0;
        var heldUnlisted = 0;
        var heldUnlistedRevenue = 0m;
        var heldUncollected = 0;
        var heldUncollectedAmount = 0m;

        foreach (var candidate in candidates)
        {
            var entry = Evaluate(settings, candidate, runId);
            await _repo.UpsertEntryAsync(entry, ct);
            switch (entry.Status)
            {
                case PayrollCommissionEntryStatuses.Included:
                    amount += entry.Amount;
                    includedEntries.Add(entry);
                    included++;
                    break;
                case PayrollCommissionEntryStatuses.HeldUnlisted:
                    heldUnlisted++;
                    heldUnlistedRevenue += entry.Revenue;
                    break;
                case PayrollCommissionEntryStatuses.HeldUncollected:
                    heldUncollected++;
                    heldUncollectedAmount += entry.Amount;
                    break;
            }
        }
        var oldHeld = await _repo.OldHeldSummaryAsync(employeeId, branchId,
            variablesFrom, ct);
        return new PayrollCommissionResult(decimal.Round(amount, 2), included,
            heldUnlisted, heldUnlistedRevenue, heldUncollected, heldUncollectedAmount,
            PayrollCommissionTargets.Group(includedEntries, settings.PayrollItemId),
            oldHeld.Count, oldHeld.Amount);
    }

    /// <summary>
    /// معاينة بلا كتابة (محاكاة صافي المرتب): نفس التقييم على مرشحي النافذة
    /// فقط بلا دفتر — المعلّقات السابقة لا تدخل المعاينة.
    /// </summary>
    public async Task<decimal> PreviewAsync(Guid employeeId, Guid? branchId,
        DateOnly variablesFrom, DateOnly variablesTo, CancellationToken ct = default) =>
        (await PreviewByItemAsync(employeeId, branchId, variablesFrom, variablesTo, ct))
        .Values.Sum();

    /// <summary>معاينة موزعة على البنود المستهدفة كما في حساب الدورة تماماً.</summary>
    public async Task<IReadOnlyDictionary<Guid, decimal>> PreviewByItemAsync(
        Guid employeeId, Guid? branchId, DateOnly variablesFrom, DateOnly variablesTo,
        CancellationToken ct = default)
    {
        var settings = await SettingsAsync(ct);
        if (!settings.IsEnabled || settings.PayrollItemId is null)
            return new Dictionary<Guid, decimal>();
        await LoadRulesAsync(ct);
        var candidates = await _repo.ListCandidatesAsync(employeeId, branchId,
            variablesFrom, variablesTo, Guid.Empty, settings.RevenueBasis, ct);
        var included = candidates
            .Where(c => c.ExecutionDate >= variablesFrom)
            .Select(c => Evaluate(settings, c, null))
            .Where(e => e.Status == PayrollCommissionEntryStatuses.Included)
            .ToList();
        return PayrollCommissionTargets.Group(included, settings.PayrollItemId);
    }

    private PayrollCommissionEntry Evaluate(PayrollCommissionSettings settings,
        PayrollCommissionCandidate candidate, Guid? runId)
    {
        var entry = new PayrollCommissionEntry
        {
            ExecutionLineId = candidate.ExecutionLineId,
            EmployeeId = candidate.EmployeeId, ItemId = candidate.ItemId,
            CategoryId = candidate.CategoryId,
            BookingId = candidate.BookingId, BranchId = candidate.BranchId,
            ExecutionDate = candidate.ExecutionDate,
            Quantity = candidate.Quantity, Revenue = candidate.Revenue
        };
        // استبعاد يدوي صريح من الشاشة يبقى مستبعداً حتى يُلغى منها.
        if (candidate.ExistingStatus == PayrollCommissionEntryStatuses.Excluded
            && candidate.ExistingNotes == "manual")
        {
            entry.Status = PayrollCommissionEntryStatuses.Excluded;
            entry.Notes = "manual";
            return entry;
        }
        var resolved = Resolve(candidate);
        if (resolved is null)
        {
            entry.Status = PayrollCommissionEntryStatuses.HeldUnlisted;
            return entry;
        }
        entry.RuleScope = resolved.Scope;
        entry.RuleId = resolved.RuleId;
        // بند القاعدة المستهدف (0299): فارغ يعني البند العام عند التجميع.
        entry.PayrollItemId = resolved.PayrollItemId;
        if (resolved.IsExcluded)
        {
            entry.Status = PayrollCommissionEntryStatuses.Excluded;
            entry.Notes = "rule";
            return entry;
        }
        // الحساب بمعادلة 0287 نفسها على القاعدة الفائزة بقيمها النهائية.
        var rule = resolved.ToEffectiveRule();
        entry.Quantity = PayrollCommissionMath.QuantityOf(rule, candidate);
        entry.Method = resolved.Method;
        entry.ProfitPercent = resolved.ProfitPercent;
        entry.EmployeePercent = resolved.EmployeePercent;
        entry.UnitValue = resolved.UnitValue;
        entry.MaxPercentOfRevenue = resolved.MaxPercentOfRevenue;
        entry.MaxAmount = PayrollCommissionMath.CapAmount(
            candidate.Revenue, resolved.MaxPercentOfRevenue);
        // القيمة قبل الحد تُلتقط في الدفتر ليبين التفصيل تطبيق الحد (0298).
        var uncappedRule = resolved.ToEffectiveRule();
        uncappedRule.MaxPercentOfRevenue = null;
        entry.UncappedAmount =
            PayrollCommissionMath.Compute(uncappedRule, null, candidate);
        entry.Amount = PayrollCommissionMath.Compute(rule, null, candidate);
        if (settings.HoldUncollectedEnabled
            && !PayrollCommissionMath.IsCollected(candidate.BookingRemaining,
                settings.CollectionTolerance))
        {
            entry.Status = PayrollCommissionEntryStatuses.HeldUncollected;
            return entry;
        }
        entry.Status = PayrollCommissionEntryStatuses.Included;
        entry.PayrollRunId = runId;
        return entry;
    }

    /// <summary>حسم القاعدة لسطر واحد: صنف ثم تصنيف، والنسب الأخص أولاً (0290).</summary>
    private PayrollCommissionResolvedRule? Resolve(PayrollCommissionCandidate candidate)
    {
        var itemRule = _rules!.FirstOrDefault(r =>
            r.ItemId == candidate.ItemId && r.IsActive);
        var categoryRule = candidate.CategoryId is { } categoryId
            ? _categoryRules!.FirstOrDefault(r => r.CategoryId == categoryId)
            : null;
        var itemException = _exceptions!.FirstOrDefault(x =>
            x.EmployeeId == candidate.EmployeeId && x.ItemId == candidate.ItemId
            && x.IsActive);
        var categoryException = candidate.CategoryId is { } exceptionCategoryId
            ? _categoryExceptions!.FirstOrDefault(x =>
                x.EmployeeId == candidate.EmployeeId
                && x.CategoryId == exceptionCategoryId && x.IsActive)
            : null;
        return PayrollCommissionResolution.Resolve(itemRule, categoryRule,
            itemException, categoryException, candidate.ExecutionDate,
            _ignoreProfitItems);
    }

    /// <summary>مجموع أجر جلسة موظف في فترة متغيرات الدورة — لحارس الازدواج.</summary>
    public Task<decimal> SessionFeeTotalAsync(Guid employeeId, DateOnly from,
        DateOnly to, CancellationToken ct = default) =>
        _repo.SessionFeeTotalAsync(employeeId, from, to, ct);
}
