using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء عمولات التنفيذ وأجر الجلسة من PayrollRunCalculationService (0287).</summary>
public sealed partial class PayrollRunCalculationService
{
    /// <summary>
    /// إعدادات العمولات وبندها وحالة تفعيله للموظف: بلا محرك أو بلا تفعيل
    /// أو بلا بند مختار/مفعَّل للموظف لا يدخل المحرك الحساب إطلاقاً.
    /// </summary>
    private async Task<(PayrollCommissionSettings? Settings, PayrollItem? Item,
        bool Activated, IReadOnlySet<Guid> ItemIds)> ResolveCommissionAsync(
        IReadOnlyList<PayrollItem> items,
        IReadOnlyList<PayrollEmployeeItem> employeeItems, CancellationToken ct)
    {
        var settings = _commissions is null ? null : await _commissions.SettingsAsync(ct);
        var item = settings is { IsEnabled: true, PayrollItemId: { } itemId }
            ? items.FirstOrDefault(x => x.Id == itemId) : null;
        // (0300) تفعيل أي بند عمولة — العام أو مستهدف قاعدة — يكفي لدخول
        // عمولته؛ غير المفعل يبقى بتنبيهه عند الحقن كما كان.
        var itemIds = _commissions is null || item is null
            ? (IReadOnlySet<Guid>)new HashSet<Guid>()
            : await _commissions.ItemIdsAsync(ct);
        var activated = itemIds.Count > 0 && employeeItems.Any(x =>
            x.IsActive && itemIds.Contains(x.PayrollItemId));
        return (settings, item, activated, itemIds);
    }

    /// <summary>
    /// حقن عمولة المحرك في مدخلات الدورة وحارس أجر الجلسة: مبلغ المحرك
    /// يدخل بند العمولة فوق تسوياته اليدوية ويُنشر COMMISSION_TOTAL
    /// للمعادلات، ووضع zero_when_commission يصفّر EXECUTION_TOTAL لمنع
    /// ازدواج مزوّد التنفيذ، والمعلّقات تظهر ملاحظات في الدورة.
    /// </summary>
    private async Task ApplyCommissionsAsync(PayrollRun run, Employee employee,
        PayrollCommissionSettings? settings, PayrollItem? commissionItem,
        bool commissionActivated, PayrollCalculationInputs built,
        Dictionary<string, decimal> mergedInputs, DateOnly variablesTo,
        decimal proratedGross, IReadOnlyList<PayrollItem> items,
        IReadOnlyList<PayrollEmployeeItem> employeeItems, CancellationToken ct)
    {
        if (_commissions is null || settings is null) return;
        if (commissionActivated && commissionItem is not null)
        {
            var commission = await _commissions.CalculateForRunAsync(run.Id, employee.Id,
                employee.BranchId, run.VariablesFrom, variablesTo, ct);
            // (0299) كل بند مستهدف يأخذ مبلغه: قواعد موجَّهة لبندها، وما لا
            // قاعدة موجَّهة له يبقى على بند الإعدادات كما كان تماماً.
            var targets = commission.AmountsByItem is { Count: > 0 } split
                ? split
                : new Dictionary<Guid, decimal> { [commissionItem.Id] = commission.Amount };
            foreach (var (targetId, targetAmount) in targets)
            {
                var target = items.FirstOrDefault(x => x.Id == targetId);
                if (target is null) continue;
                mergedInputs[target.Code] =
                    built.Values.GetValueOrDefault(target.Code) + targetAmount;
                var cell = employeeItems.FirstOrDefault(x => x.PayrollItemId == targetId);
                if (cell is not { IsActive: true })
                    await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                        "PAYROLL_COMMISSION_TARGET_NOT_ACTIVATED",
                        $"{NameAr(employee)}: عمولة بمبلغ {targetAmount:N2} " +
                        $"موجَّهة لبند «{target.NameAr}» غير المفعّل في ملفه، " +
                        "فلن تظهر في الدورة. فعّل البند للموظف ثم أعد الحساب.",
                        $"{NameEn(employee)}: commission of {targetAmount:N2} " +
                        $"targets the item '{target.NameEn ?? target.NameAr}', " +
                        "which is not active in the employee's file, so it will " +
                        "not appear in the run. Activate the item, then recalculate.",
                        ct);
                else if (cell.Amount != 0)
                    await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                        "PAYROLL_COMMISSION_TARGET_HAS_VALUE",
                        $"{NameAr(employee)}: بند العمولة «{target.NameAr}» في " +
                        $"ملفه فيه قيمة ثابتة {cell.Amount:N2}، وبنود العمولة " +
                        $"تأخذ مبلغ المحرك فقط ({targetAmount:N2})، فتُتجاهل " +
                        "القيمة الثابتة في الدورة وفي إجمالي العقد. صفّرها من ملفه.",
                        $"{NameEn(employee)}: the commission item " +
                        $"'{target.NameEn ?? target.NameAr}' carries a fixed " +
                        $"value of {cell.Amount:N2} in the file; commission items " +
                        $"take the engine amount only ({targetAmount:N2}), so the " +
                        "fixed value is ignored in the run and in contract gross. " +
                        "Set it to zero in the profile.", ct);
            }
            mergedInputs["COMMISSION_TOTAL"] = commission.Amount;
            if (string.Equals(settings.ExecutionProviderMode,
                    PayrollCommissionProviderModes.ZeroWhenCommission,
                    StringComparison.OrdinalIgnoreCase))
                mergedInputs[PayrollProviderCatalog.Execution.VariableName] = 0m;
            if (commission.HeldUnlistedCount > 0)
                await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                    "PAYROLL_COMMISSION_HELD_UNLISTED",
                    $"{NameAr(employee)}: عنده {commission.HeldUnlistedCount} " +
                    "جلسة منفذة عمولتها معلّقة لأن الصنف أو تصنيفه بلا قاعدة " +
                    $"عمولة (إيرادها {commission.HeldUnlistedRevenue:N2}). " +
                    "أضف قاعدة من شاشة العمولات أو استبعد الصنف صراحة.",
                    $"{NameEn(employee)}: has {commission.HeldUnlistedCount} " +
                    "performed session(s) with held commission because the item " +
                    "or its category has no commission rule (revenue " +
                    $"{commission.HeldUnlistedRevenue:N2}). Add a rule in the " +
                    "commissions screen or explicitly exclude the item.", ct);
            if (commission.OldHeldCount > 0)
                await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                    "PAYROLL_COMMISSION_OLD_HELD",
                    $"{NameAr(employee)}: عنده {commission.OldHeldCount} عمولة " +
                    "معلّقة من قبل فترة المتغيرات بمبلغ " +
                    $"{commission.OldHeldAmount:N2}، وهي ليست في هذه الدورة. " +
                    "راجعها في قائمة متابعة المعلّقات قبل الفترة في شاشة العمولات.",
                    $"{NameEn(employee)}: has {commission.OldHeldCount} held " +
                    "commission(s) from before the variables period worth " +
                    $"{commission.OldHeldAmount:N2}, and they are not in this " +
                    "run. See the held-before-period follow-up list in the " +
                    "commissions screen.", ct);
            if (commission.HeldUncollectedCount > 0)
                await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                    "PAYROLL_COMMISSION_HELD_UNCOLLECTED",
                    $"{NameAr(employee)}: عنده {commission.HeldUncollectedCount} " +
                    "عمولة معلّقة حتى يكتمل تحصيل إيرادها، بمبلغ " +
                    $"{commission.HeldUncollectedAmount:N2}. ستدخل أول دورة " +
                    "بعد اكتمال التحصيل.",
                    $"{NameEn(employee)}: has {commission.HeldUncollectedCount} " +
                    "commission(s) held until their revenue is fully collected, " +
                    $"worth {commission.HeldUncollectedAmount:N2}. They will " +
                    "enter the first run after collection completes.", ct);
        }

        // حارس أجر الجلسة: أجر جلسة في فترة المتغيرات مع مرتب مفعَّل
        // (إجمالي عقد موجب) ملاحظة تنبيه/مانعة حسب إعداد الشاشة.
        var guardMode = PayrollSessionFeeGuardModes.Normalize(settings.SessionFeeGuardMode);
        if (guardMode == PayrollSessionFeeGuardModes.Off || proratedGross <= 0) return;
        var sessionFees = await _commissions.SessionFeeTotalAsync(employee.Id,
            run.VariablesFrom, variablesTo, ct);
        if (sessionFees > 0)
            await AddIssueAsync(run.Id,
                guardMode == PayrollSessionFeeGuardModes.Blocking
                    ? PayrollIssueSeverities.Blocking : PayrollIssueSeverities.Warning,
                "PAYROLL_SESSION_FEE_WITH_SALARY",
                $"{NameAr(employee)}: صُرف له أجر جلسات {sessionFees:N2} في " +
                "فترة المتغيرات مع أن له مرتباً مفعّلاً في الدورة. راجع حتى " +
                "لا يُدفع له مرتين عن نفس العمل.",
                $"{NameEn(employee)}: was paid session fees of {sessionFees:N2} " +
                "in the variables period while also having an active salary " +
                "in the run. Check that the same work is not paid twice.", ct);
    }
}
