using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>نتيجة عمولة موظف في دورة: المحتسب والمعلّق بأسبابه (للملاحظات).</summary>
public sealed record PayrollCommissionResult(
    decimal Amount, int IncludedCount,
    int HeldUnlistedCount, decimal HeldUnlistedRevenue,
    int HeldUncollectedCount, decimal HeldUncollectedAmount);

/// <summary>
/// محرك عمولات التنفيذ (0287) — يعمل داخل حساب الدورة فقط عند تفعيله من
/// الشاشة واختيار بند مرتبات وتفعيله للموظف:
/// 1) المرشحون سطور التنفيذ الفعلي المرحَّلة المنسوبة للموظف في نافذة
///    متغيرات الدورة (نفس شروط مزوّد التنفيذ) + معلّقات دفتره السابقة؛
/// 2) صنف بلا قاعدة مفعّلة: عمولته معلّقة (held_unlisted) بكمية وإيراد
///    ظاهرين في قائمة التبليغ — لا صفر صامت — وتُحسم بإدراج الصنف في
///    جدول القواعد أو استبعاده صراحة (قاعدة مستبعدة أو استبعاد يدوي)؛
/// 3) إيقاف غير المحصّل (إن فُعِّل): حجز متبقيه فوق السماح تُعلَّق عمولته
///    بمبلغها المحسوب على إجمالي قيمة السطر، وتُفرج في أول دورة بعد
///    اكتمال التحصيل؛
/// 4) المحتسب يُكتب في الدفتر مرتبطاً بالدورة (صف فريد لكل سطر تنفيذ فلا
///    حساب مزدوج أبداً، وإعادة حساب الدورة نفسها تعيد تقييم صفوفها فقط)؛
/// 5) الحساب بقاعدة الصنف واستثناء الموظف عليها (يتغلب على العام) وقت
///    الاحتساب، ولقطة النسب محفوظة في صف الدفتر.
/// </summary>
public sealed class PayrollCommissionEngine
{
    private readonly IPayrollCommissionRepository _repo;
    private PayrollCommissionSettings? _settings;
    private IReadOnlyList<PayrollCommissionItemRule>? _rules;
    private IReadOnlyList<PayrollCommissionEmployeeException>? _exceptions;

    public PayrollCommissionEngine(IPayrollCommissionRepository repo) => _repo = repo;

    /// <summary>الإعدادات (مخبأة لعمر الخدمة المحدود النطاق = طلب/دورة واحدة).</summary>
    public async Task<PayrollCommissionSettings> SettingsAsync(
        CancellationToken ct = default) =>
        _settings ??= await _repo.GetSettingsAsync(ct);

    private async Task LoadRulesAsync(CancellationToken ct)
    {
        _rules ??= await _repo.ListRulesAsync(ct);
        _exceptions ??= await _repo.ListExceptionsAsync(ct);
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
        return new PayrollCommissionResult(decimal.Round(amount, 2), included,
            heldUnlisted, heldUnlistedRevenue, heldUncollected, heldUncollectedAmount);
    }

    /// <summary>
    /// معاينة بلا كتابة (محاكاة صافي المرتب): نفس التقييم على مرشحي النافذة
    /// فقط بلا دفتر — المعلّقات السابقة لا تدخل المعاينة.
    /// </summary>
    public async Task<decimal> PreviewAsync(Guid employeeId, Guid? branchId,
        DateOnly variablesFrom, DateOnly variablesTo, CancellationToken ct = default)
    {
        var settings = await SettingsAsync(ct);
        if (!settings.IsEnabled || settings.PayrollItemId is null) return 0m;
        await LoadRulesAsync(ct);
        var candidates = await _repo.ListCandidatesAsync(employeeId, branchId,
            variablesFrom, variablesTo, Guid.Empty, settings.RevenueBasis, ct);
        return decimal.Round(candidates
            .Where(c => c.ExecutionDate >= variablesFrom)
            .Select(c => Evaluate(settings, c, null))
            .Where(e => e.Status == PayrollCommissionEntryStatuses.Included)
            .Sum(e => e.Amount), 2);
    }

    private PayrollCommissionEntry Evaluate(PayrollCommissionSettings settings,
        PayrollCommissionCandidate candidate, Guid? runId)
    {
        var entry = new PayrollCommissionEntry
        {
            ExecutionLineId = candidate.ExecutionLineId,
            EmployeeId = candidate.EmployeeId, ItemId = candidate.ItemId,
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
        var rule = _rules!.FirstOrDefault(r => r.ItemId == candidate.ItemId && r.IsActive);
        if (rule is null)
        {
            entry.Status = PayrollCommissionEntryStatuses.HeldUnlisted;
            return entry;
        }
        if (rule.IsExcluded)
        {
            entry.Status = PayrollCommissionEntryStatuses.Excluded;
            entry.Notes = "rule";
            return entry;
        }
        var exception = _exceptions!.FirstOrDefault(x =>
            x.EmployeeId == candidate.EmployeeId && x.ItemId == candidate.ItemId
            && x.IsActive);
        var rates = PayrollCommissionMath.ResolveRates(rule, exception);
        entry.Quantity = PayrollCommissionMath.QuantityOf(rule, candidate);
        entry.Method = rule.Method;
        entry.ProfitPercent = rule.ProfitPercent;
        entry.EmployeePercent = rates.EmployeePercent;
        entry.UnitValue = rates.UnitValue;
        entry.Amount = PayrollCommissionMath.Compute(rule, exception, candidate);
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

    /// <summary>مجموع أجر جلسة موظف في فترة متغيرات الدورة — لحارس الازدواج.</summary>
    public Task<decimal> SessionFeeTotalAsync(Guid employeeId, DateOnly from,
        DateOnly to, CancellationToken ct = default) =>
        _repo.SessionFeeTotalAsync(employeeId, from, to, ct);
}
