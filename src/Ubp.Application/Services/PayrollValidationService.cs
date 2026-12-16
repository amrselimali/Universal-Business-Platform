using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// المرحلة 3 (0288) — فحوصات قبل الاعتماد وبوابات قبل الحساب وإعدادات
/// المخرجات، كلها مضبوطة من شاشة «فحوصات ومخرجات المرتبات». الفحوصات
/// تُنتج ملاحظات بالدليل على الدورة فقط — لا خصم تلقائي أبداً — وشدّتها
/// (تنبيه/مانعة) وحدودها وتفعيلها من الشاشة؛ والمعطّل لا ينتج شيئاً.
/// </summary>
public sealed partial class PayrollValidationService
{
    private readonly IPayrollValidationRepository _repo;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;

    public PayrollValidationService(IPayrollValidationRepository repo,
        PermissionService permissions, PayrollAuditWriter audit)
    {
        _repo = repo; _permissions = permissions; _audit = audit;
    }

    private async Task RequireEditAsync(ActorContext actor, CancellationToken ct)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollValidationOutputs,
                ActionCodes.Edit, ct))
            throw new ForbiddenException();
    }

    public Task<IReadOnlyList<PayrollCheckRule>> ListRulesAsync(
        CancellationToken ct = default) => _repo.ListRulesAsync(ct);

    public async Task SaveRuleAsync(PayrollCheckRule rule, ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        // توحيد اختيار التصنيفات: القائمة هي الأصل، والتصنيف الواحد
        // القديم وحده يُعامل اختياراً واحداً (0308).
        rule.ItemCategoryIds = rule.EffectiveItemCategoryIds();
        rule.ItemCategoryId = rule.ItemCategoryIds.FirstOrDefault()
            is var first && first != Guid.Empty ? first : null;
        if (rule.IsEnabled
            && rule.CheckCode
                == PayrollCheckCodes.ExecutedQuantityCategoryOverLimit
            && (rule.ItemCategoryIds.Count == 0
                || rule.ThresholdValue is null))
            throw new ValidationAppException(
                "validation.payroll_executed_quantity_check");
        if (rule.Severity is not (PayrollIssueSeverities.Warning
                or PayrollIssueSeverities.Blocking)
            || !PayrollCheckAppliesTo.IsValid(rule.AppliesTo)
            || rule.ThresholdValue < 0 || rule.ThresholdValue2 < 0)
            throw new ValidationAppException("validation.payroll_check_rule");
        await _repo.SaveRuleAsync(rule, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_check_rules", rule.CheckCode, "SAVE",
            null, new { rule.IsEnabled, rule.Severity, rule.ThresholdValue,
                rule.ThresholdValue2, rule.AppliesTo, rule.ItemCategoryId,
                itemCategoryIds = rule.ItemCategoryIds }, ct);
    }

    public Task<IReadOnlyList<PayrollItemPriceRange>> ListPriceRangesAsync(
        CancellationToken ct = default) => _repo.ListPriceRangesAsync(ct);

    public async Task SavePriceRangeAsync(PayrollItemPriceRange range, ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        if (range.ItemId == Guid.Empty
            || (range.MinPrice is null && range.MaxPrice is null)
            || range.MinPrice < 0 || range.MaxPrice < 0
            || (range.MinPrice is { } min && range.MaxPrice is { } max && max < min))
            throw new ValidationAppException("validation.payroll_price_range");
        await _repo.SavePriceRangeAsync(range, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_item_price_ranges",
            range.ItemId.ToString(), "SAVE", null,
            new { range.MinPrice, range.MaxPrice, range.IsEnabled }, ct);
    }

    public async Task DeletePriceRangeAsync(Guid itemId, ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        await _repo.DeletePriceRangeAsync(itemId, ct);
        await _audit.WriteAsync(actor, "payroll_item_price_ranges",
            itemId.ToString(), "DELETE", null, null, ct);
    }

    public Task<PayrollOutputSettings> GetOutputSettingsAsync(
        CancellationToken ct = default) => _repo.GetOutputSettingsAsync(ct);

    public async Task SaveOutputSettingsAsync(PayrollOutputSettings settings,
        IReadOnlyCollection<Guid> groupItemIds, ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        if (string.IsNullOrWhiteSpace(settings.AttendanceGroupLabelAr)
            || string.IsNullOrWhiteSpace(settings.AttendanceGroupLabelEn)
            || settings.NetRoundingStep <= 0)
            throw new ValidationAppException("validation.payroll_output_settings");
        await _repo.SaveOutputSettingsAsync(settings, actor.UserId, ct);
        await _repo.SaveGroupItemIdsAsync(groupItemIds, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_output_settings", "1", "SAVE", null,
            new { settings.ShowRegisterTotals, settings.GroupAttendanceItems,
                settings.TransferFeeAccountId, settings.NetRoundingEnabled,
                settings.NetRoundingStep, groupItems = groupItemIds.Count }, ct);
    }

    public Task<IReadOnlyList<Guid>> ListGroupItemIdsAsync(
        CancellationToken ct = default) => _repo.ListGroupItemIdsAsync(ct);

    public Task<IReadOnlyList<PayrollCashDenomination>> ListDenominationsAsync(
        CancellationToken ct = default) => _repo.ListDenominationsAsync(ct);

    public async Task SaveDenominationAsync(PayrollCashDenomination denomination,
        ActorContext actor, CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        if (denomination.Value <= 0)
            throw new ValidationAppException("validation.payroll_denomination");
        await _repo.SaveDenominationAsync(denomination, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_cash_denominations",
            denomination.Id.ToString(), "SAVE", null,
            new { denomination.Value, denomination.IsEnabled }, ct);
    }

    public async Task DeleteDenominationAsync(Guid id, ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        await _repo.DeleteDenominationAsync(id, ct);
        await _audit.WriteAsync(actor, "payroll_cash_denominations",
            id.ToString(), "DELETE", null, null, ct);
    }

    /// <summary>فحوصات قبل الاعتماد المفعّلة على دورة (بيانات + خصومات مشتبه فيها).</summary>
    public async Task<IReadOnlyList<PayrollCheckFinding>> RunPreApprovalChecksAsync(
        PayrollRun originalRun, CancellationToken ct = default)
    {
        var run = EffectiveRun(originalRun);
        var rules = (await _repo.ListRulesAsync(ct))
            .Where(r => r.IsEnabled && r.Phase == PayrollCheckPhases.PreApproval)
            .ToList();
        var findings = new List<PayrollCheckFinding>();
        foreach (var rule in rules)
            findings.AddRange(await EvaluateAsync(rule, run, rule.Severity, ct));
        return await FilterToRunGroupAsync(run, findings, ct);
    }

    /// <summary>
    /// بوابات قبل الحساب: استكمال البيانات (بصمة ناقصة/عمولات معلّقة/
    /// بيانات موظف ناقصة) وبوابة التحقق (فحوصات البيانات المفعّلة قبل
    /// الاعتماد تُقيَّم قبل الحساب بشدّة البوابة). الحدّ = أقصى عدد
    /// مسموح به إجمالاً؛ تجاوزه يُنتج قائمة النقص بالدليل.
    /// </summary>
    public async Task<IReadOnlyList<PayrollCheckFinding>> RunPreCalculationGatesAsync(
        PayrollRun originalRun, CancellationToken ct = default)
    {
        var run = EffectiveRun(originalRun);
        var all = await _repo.ListRulesAsync(ct);
        var findings = new List<PayrollCheckFinding>();
        foreach (var gate in all.Where(r => r.IsEnabled
                     && r.Phase == PayrollCheckPhases.PreCalculation))
        {
            if (gate.CheckCode == PayrollCheckCodes.GatePrecalcVerification)
            {
                foreach (var rule in all.Where(r => r.IsEnabled
                             && PayrollCheckCodes.DataChecks.Contains(r.CheckCode)))
                    findings.AddRange(await EvaluateAsync(rule, run, gate.Severity, ct,
                        gate.CheckCode));
                continue;
            }
            var rows = gate.CheckCode switch
            {
                PayrollCheckCodes.GateIncompletePunches =>
                    await _repo.IncompletePunchesAsync(run.BranchId,
                        run.VariablesFrom, run.VariablesTo, ct),
                PayrollCheckCodes.GateHeldCommissions =>
                    await _repo.HeldCommissionsAsync(run.BranchId, run.VariablesTo, ct),
                PayrollCheckCodes.GateMissingEmployeeData =>
                    await _repo.MissingEmployeeDataAsync(run.BranchId, ct),
                _ => Array.Empty<PayrollCheckEvidenceRow>()
            };
            var allowed = (int)(gate.ThresholdValue ?? 0);
            if (rows.Sum(r => r.Count) <= allowed) continue;
            findings.AddRange(rows.Select(row =>
            {
                var (ar, en) = GateMessage(gate.CheckCode, row);
                return new PayrollCheckFinding(
                    gate.CheckCode, gate.Severity, row.EmployeeId, ar, en);
            }));
        }
        return await FilterToRunGroupAsync(run, findings, ct);
    }

    /// <summary>تسجيل النتائج ملاحظات VAL_* على الدورة مع حفظ التجاوزات الموثقة.</summary>
    public Task RecordFindingsAsync(Guid runId,
        IReadOnlyList<PayrollCheckFinding> findings, CancellationToken ct = default) =>
        _repo.ReplaceValidationIssuesAsync(runId, findings, ct);

    /// <summary>
    /// نسخة الدورة بنافذة متغيرات مقصوصة عند لحظة القطع كما يقرأها
    /// الحساب بالحرف (0305): الفحص لا يرى سجلات تجاهلها الحساب بعد
    /// القطع، ولا يفوته ما دخل الحساب داخل النافذة.
    /// </summary>
    private static PayrollRun EffectiveRun(PayrollRun run) => new()
    {
        Id = run.Id, Status = run.Status, RunType = run.RunType,
        SourceRunId = run.SourceRunId, BranchId = run.BranchId,
        GroupId = run.GroupId, BranchName = run.BranchName,
        GroupName = run.GroupName, SalaryFrom = run.SalaryFrom,
        SalaryTo = run.SalaryTo, VariablesFrom = run.VariablesFrom,
        VariablesTo = PayrollWindow.ClampTo(
            run.VariablesFrom, run.VariablesTo, run.CutoffAt),
        ExpectedPaymentDate = run.ExpectedPaymentDate,
        CutoffAt = run.CutoffAt, VariablesToBeforeCutoff = run.VariablesTo,
        CreatedBy = run.CreatedBy,
        Version = run.Version
    };

    /// <summary>
    /// توحيد نطاق الفحص مع الحساب (0305): دورة بمجموعة لا تُنتج
    /// ملاحظات عن موظفين خارج مجموعتها — الحساب لا يحسبهم أصلاً.
    /// </summary>
    private async Task<IReadOnlyList<PayrollCheckFinding>> FilterToRunGroupAsync(
        PayrollRun run, List<PayrollCheckFinding> findings, CancellationToken ct)
    {
        if (run.GroupId is not { } groupId) return findings;
        var members = (await _repo.RunGroupEmployeeIdsAsync(groupId, ct))
            .ToHashSet();
        return findings.Where(f => f.EmployeeId is null
            || members.Contains(f.EmployeeId.Value)).ToList();
    }
}
