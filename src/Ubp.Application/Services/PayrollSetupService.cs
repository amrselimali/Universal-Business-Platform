using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// شاشة إعداد المرتبات الأولي: تجميع خطوات الإعداد وحالة كل خطوة من
/// البيانات الفعلية مع روابط شاشاتها، والإعداد الجاهز بضغطة واحدة الذي
/// يعرض ما سيتغير أولاً ثم يكتب قيماً شائعة في الإعدادات القائمة فقط
/// (سياسات الوردية، سياسة خصم الغياب، قواعد الفحوصات والبوابات، إيقاف
/// عمولة غير المحصّل إن كان المحرك مضبوطاً ببند، وتفعيل تقريب صرف
/// الصافي بقيمته المضبوطة). لا ينشئ ورديات ولا
/// بنوداً، ولا يفعّل محرك عمولات بلا بند، ولا يمس نسباً أو جداول أو
/// حدوداً مضبوطة؛ وكل قيمة قابلة للتعديل بعدها من شاشتها الأصلية.
/// </summary>
public sealed class PayrollSetupService
{
    private readonly IPayrollShiftRepository _shifts;
    private readonly IPayrollConfigurationRepository _configuration;
    private readonly IPayrollValidationRepository _validation;
    private readonly IPayrollCommissionRepository _commissions;
    private readonly IPayrollSetupRepository _setup;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly IEmployeeRepository? _employees;
    private readonly SeniorVisibilityContext? _seniorContext;

    public PayrollSetupService(IPayrollShiftRepository shifts,
        IPayrollConfigurationRepository configuration,
        IPayrollValidationRepository validation,
        IPayrollCommissionRepository commissions,
        IPayrollSetupRepository setup,
        PermissionService permissions, PayrollAuditWriter audit,
        SeniorVisibilityGuard? seniorGuard = null, IEmployeeRepository? employees = null,
        SeniorVisibilityContext? seniorContext = null)
    {
        _shifts = shifts;
        _configuration = configuration;
        _validation = validation;
        _commissions = commissions;
        _setup = setup;
        _permissions = permissions;
        _audit = audit;
        _seniorGuard = seniorGuard; _employees = employees; _seniorContext = seniorContext;
    }

    /// <summary>الشاشات الجديدة التي تُفحص منح عرضها في خطوة الصلاحيات.</summary>
    public static IReadOnlyList<string> PermissionScreenCodes { get; } = new[]
    {
        ScreenCodes.PayrollSetup, ScreenCodes.PayrollCommissions,
        ScreenCodes.PayrollValidationOutputs
    };

    /// <summary>حالة خطوات الإعداد من البيانات الفعلية (عرض الشاشة الجديدة).</summary>
    public async Task<IReadOnlyList<PayrollSetupStep>> GetStepsAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollSetup,
                ActionCodes.View, ct))
            throw new ForbiddenException();
        await PayrollSeniorVisibility.ResolveAsync(_seniorGuard, _seniorContext, actor, ct);
        return PayrollSetupSteps.Build(await LoadCountsAsync(ct));
    }

    private async Task<PayrollSetupCounts> LoadCountsAsync(CancellationToken ct)
    {
        var counts = new PayrollSetupCounts();
        // بلا تضمين غير النشطة: القائمة هي البنود النشطة نفسها.
        counts.ActiveItems = (await _configuration.ListItemsAsync(false, ct)).Count;
        var policies = await _configuration.ListItemPoliciesAsync(null, ct);
        counts.ActivePolicies = policies.Count(p => p.IsActive);
        var absence = CurrentAbsencePolicy(policies);
        counts.MissingDayEnabled = absence is not null
            && PayrollSetupPreset.HasMissingDayKeys(absence);

        var shifts = (await _shifts.ListAsync(ct)).Where(s => s.IsActive).ToList();
        counts.ActiveShifts = shifts.Count;
        counts.ShiftsWithCommonRules =
            shifts.Count(PayrollSetupPreset.HasCommonAttendanceRules);

        var settings = await _commissions.GetSettingsAsync(ct);
        counts.CommissionEngineEnabled = settings.IsEnabled;
        counts.CommissionItemSet = settings.PayrollItemId is not null;
        counts.ActiveCommissionRules = (await _commissions.ListRulesAsync(ct))
            .Count(r => r.IsActive && !r.IsExcluded);
        // عدّ الاستثناءات بلا المحجوبين بلا صلاحية (0326).
        var hiddenIds = await PayrollSeniorVisibility.HiddenIdsAsync(_employees,
            _seniorContext?.CanViewSeniorManagement ?? false, ct);
        counts.ActiveCommissionExceptions = (await _commissions.ListExceptionsAsync(ct))
            .Count(e => e.IsActive && !hiddenIds.Contains(e.EmployeeId));

        var rules = await _validation.ListRulesAsync(ct);
        counts.TotalChecks = rules.Count;
        counts.EnabledChecks = rules.Count(r => r.IsEnabled);

        // حالة تقريب صرف الصافي الحقيقية من إعدادات المخرجات نفسها.
        var output = await _validation.GetOutputSettingsAsync(ct);
        counts.NetRoundingEnabled = output.NetRoundingEnabled;
        counts.NetRoundingStep = output.NetRoundingStep;

        await _setup.FillCountsAsync(counts, PermissionScreenCodes, ct);
        return counts;
    }

    /// <summary>سياسة خصم الغياب السارية اليوم (أحدث بداية سارية مفعّلة).</summary>
    private static PayrollItemPolicy? CurrentAbsencePolicy(
        IReadOnlyList<PayrollItemPolicy> policies)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return policies
            .Where(p => p.IsActive
                && string.Equals(p.Method, PayrollItemPolicyMethods.Absence,
                    StringComparison.OrdinalIgnoreCase)
                && p.EffectiveFrom <= today
                && (p.EffectiveTo is null || p.EffectiveTo >= today))
            .OrderByDescending(p => p.EffectiveFrom)
            .FirstOrDefault();
    }

    /// <summary>
    /// قائمة ما سيغيّره الإعداد الجاهز قبل أي كتابة — الخطوة الناقصة
    /// (بلا وردية/بلا سياسة غياب/بلا بند عمولة) تُذكر صراحة لا خطأ صامت.
    /// </summary>
    public async Task<IReadOnlyList<PayrollSetupPreviewItem>> PreviewPresetAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        await RequirePresetPermissionAsync(actor, ct);
        return await BuildPreviewAsync(ct);
    }

    private async Task<IReadOnlyList<PayrollSetupPreviewItem>> BuildPreviewAsync(
        CancellationToken ct)
    {
        var shifts = (await _shifts.ListAsync(ct)).Count(s => s.IsActive);
        var absence = CurrentAbsencePolicy(
            await _configuration.ListItemPoliciesAsync(null, ct));
        var settings = await _commissions.GetSettingsAsync(ct);
        var output = await _validation.GetOutputSettingsAsync(ct);
        // قيمة التقريب التي ستظهر في المعاينة هي المضبوطة فعلاً،
        // أو افتراضي النموذج إن كانت المضبوطة غير صالحة.
        var roundingStep = output.NetRoundingStep > 0
            ? output.NetRoundingStep
            : new PayrollOutputSettings().NetRoundingStep;
        return new[]
        {
            shifts > 0
                ? new PayrollSetupPreviewItem(PayrollSetupPreviewCodes.Shifts,
                    shifts, false)
                : new PayrollSetupPreviewItem(PayrollSetupPreviewCodes.ShiftsMissing,
                    0, true),
            absence is not null
                ? new PayrollSetupPreviewItem(PayrollSetupPreviewCodes.MissingDay,
                    1, false)
                : new PayrollSetupPreviewItem(
                    PayrollSetupPreviewCodes.MissingDayMissing, 0, true),
            new PayrollSetupPreviewItem(PayrollSetupPreviewCodes.Checks,
                PayrollSetupPreset.BasicCheckCodes.Count, false),
            settings.PayrollItemId is not null
                ? new PayrollSetupPreviewItem(
                    PayrollSetupPreviewCodes.HoldUncollected, 1, false)
                : new PayrollSetupPreviewItem(
                    PayrollSetupPreviewCodes.HoldUncollectedMissing, 0, true),
            // تقريب الصرف ضمن المعاينة قبل أي تطبيق: سيُفعَّل بقيمته
            // المضبوطة، أو هو مفعّل أصلاً فيبقى كما هو.
            output.NetRoundingEnabled && output.NetRoundingStep > 0
                ? new PayrollSetupPreviewItem(
                    PayrollSetupPreviewCodes.NetRoundingOn, 1, false,
                    roundingStep)
                : new PayrollSetupPreviewItem(
                    PayrollSetupPreviewCodes.NetRounding, 1, false,
                    roundingStep)
        };
    }

    /// <summary>
    /// تطبيق الإعداد الجاهز بعد تأكيد المستخدم لقائمة التغييرات. يكتب في
    /// الإعدادات القائمة فقط عبر مستودعاتها نفسها، ويعيد القائمة نفسها
    /// بما طُبّق وما بقي ناقصاً.
    /// </summary>
    public async Task<IReadOnlyList<PayrollSetupPreviewItem>> ApplyPresetAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        await RequirePresetPermissionAsync(actor, ct);
        var preview = await BuildPreviewAsync(ct);

        foreach (var shift in (await _shifts.ListAsync(ct)).Where(s => s.IsActive))
        {
            PayrollSetupPreset.ApplyToShift(shift);
            await _shifts.UpsertAsync(shift, ct);
        }

        var absence = CurrentAbsencePolicy(
            await _configuration.ListItemPoliciesAsync(null, ct));
        if (absence is not null)
        {
            PayrollSetupPreset.ApplyToAbsencePolicy(absence);
            await _configuration.SaveItemPolicyAsync(absence, actor.UserId, ct);
        }

        var rules = await _validation.ListRulesAsync(ct);
        foreach (var rule in rules.Where(r =>
                     PayrollSetupPreset.BasicCheckCodes.Contains(r.CheckCode)))
        {
            rule.IsEnabled = true;
            rule.Severity = PayrollIssueSeverities.Warning;
            await _validation.SaveRuleAsync(rule, actor.UserId, ct);
        }

        var settings = await _commissions.GetSettingsAsync(ct);
        if (settings.PayrollItemId is not null)
        {
            settings.HoldUncollectedEnabled = true;
            await _commissions.SaveSettingsAsync(settings, actor.UserId, ct);
        }

        // تقريب صرف الصافي: يُفعَّل فقط هنا بعد تأكيد المعاينة، بقيمته
        // المضبوطة وبقية إعدادات المخرجات كما هي (قراءة ثم كتابة الصف).
        var output = await _validation.GetOutputSettingsAsync(ct);
        PayrollSetupPreset.ApplyToOutputSettings(output);
        await _validation.SaveOutputSettingsAsync(output, actor.UserId, ct);

        await _audit.WriteAsync(actor, "payroll_setup_preset", "1", "UPDATE", null,
            new
            {
                shifts = preview[0].Count,
                missing_day = absence is not null,
                checks = PayrollSetupPreset.BasicCheckCodes.Count,
                hold_uncollected = settings.PayrollItemId is not null,
                net_rounding_enabled = output.NetRoundingEnabled,
                net_rounding_step = output.NetRoundingStep
            }, ct);
        return preview;
    }

    /// <summary>
    /// صلاحية الإعداد الجاهز خادمياً: تعديل شاشة إعداد المرتبات، أو تعديل
    /// كل الشاشات المعنية (حضور/سياسات بنود/فحوصات/عمولات) معاً.
    /// </summary>
    private async Task RequirePresetPermissionAsync(ActorContext actor,
        CancellationToken ct)
    {
        if (await _permissions.HasAsync(actor, ScreenCodes.PayrollSetup,
                ActionCodes.Edit, ct))
            return;
        foreach (var screen in new[]
                 {
                     ScreenCodes.PayrollAttendance, ScreenCodes.PayrollItemPolicies,
                     ScreenCodes.PayrollValidationOutputs, ScreenCodes.PayrollCommissions
                 })
        {
            if (!await _permissions.HasAsync(actor, screen, ActionCodes.Edit, ct))
                throw new ForbiddenException();
        }
    }
}
