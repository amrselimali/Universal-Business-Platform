using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء فحوصات وبوابات المرحلة 3 (0288) من خدمة حساب الدورة.</summary>
public sealed partial class PayrollRunCalculationService
{
    /// <summary>
    /// بوابات قبل الحساب: استكمال البيانات والتحقق. المانعة توقف الحساب
    /// قبل أي موظف وتترك قائمة النقص ملاحظات على الدورة بحالة «تحتاج
    /// تصحيحاً»؛ والتنبيهية تُسجَّل ويستمر الحساب. بلا تفعيل لا أثر.
    /// </summary>
    private async Task<(PayrollCheckFinding[] Findings,
        PayrollRunCalculationSummary? Blocked)> RunValidationGatesAsync(
        PayrollRun run, PayrollRun calculating, CancellationToken ct)
    {
        if (_validation is null || PayrollRunTypes.IsAdjustment(run.RunType))
            return (Array.Empty<PayrollCheckFinding>(), null);
        var findings = (await _validation.RunPreCalculationGatesAsync(run, ct)).ToArray();
        if (findings.Length == 0) return (findings, null);
        await _validation.RecordFindingsAsync(run.Id, findings, ct);
        var blocking = findings.Count(f => PayrollRunWorkflow.IsBlocker(f.Severity));
        if (blocking == 0) return (findings, null);
        var gated = await TransitionAsync(calculating,
            PayrollRunStatuses.NeedsCorrection, ct);
        return (findings, new PayrollRunCalculationSummary(run.Id, 0, 0, 0, 0,
            blocking, gated.Status));
    }

    /// <summary>
    /// فحوصات قبل الاعتماد على النتائج والبيانات الحالية بعد الحساب،
    /// مع نتائج البوابات التنبيهية في تسجيل واحد — المانعة تنقل الدورة
    /// «تحتاج تصحيحاً» بآلية الملاحظات القائمة.
    /// </summary>
    private async Task RecordValidationChecksAsync(PayrollRun run,
        PayrollCheckFinding[] gateFindings, CancellationToken ct)
    {
        if (_validation is null || PayrollRunTypes.IsAdjustment(run.RunType)) return;
        var findings = await _validation.RunPreApprovalChecksAsync(run, ct);
        var combined = gateFindings.Concat(findings).ToList();
        if (combined.Count > 0)
            await _validation.RecordFindingsAsync(run.Id, combined, ct);
    }
}
