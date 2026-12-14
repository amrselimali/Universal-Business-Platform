using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed partial class PayrollRunCalculationService
{
    /// <summary>
    /// حلّ ضريبة موظف واحد من معاملته: المعاملة ← سياستها؛ والرصيد يُربط بالسياسة
    /// والمعاملة حتى لا يُرحَّل رصيد سياسة قديمة عند تغيير السياسة.
    /// كود معاملة غير موجود أو سياسة معاملة مفقودة ← رفض صريح باسم الموظف
    /// (يتحول في الدورة إلى موظف فاشل + ملاحظة مانعة باسمه)؛ كود فارغ ← سياسة الشركة.
    /// </summary>
    private async Task<(PayrollTaxTreatment? Treatment, PayrollTaxPolicy? Policy,
        Guid? PolicyId, Guid? TreatmentId)> ResolveEmployeeTaxAsync(Employee employee,
        PayrollEmployeeProfile? profile, PayrollTaxPolicy? companyTaxPolicy, DateOnly asOf,
        CancellationToken ct)
    {
        var code = profile?.TaxTreatmentCode?.Trim();
        if (string.IsNullOrWhiteSpace(code)) return (null, companyTaxPolicy, null, null);
        var treatment = await _statutory.GetTaxTreatmentAsync(code, ct)
            ?? throw new InvalidOperationException(
                $"PAYROLL_TAX_TREATMENT_NOT_FOUND: employee {employee.NameAr} ({employee.Code}) " +
                $"has unknown tax treatment '{code}'.");
        // المرحلة 1: معاملة معطّلة، أو تاريخ سريانها على ملف الموظف بعد نهاية
        // فترة الدورة، لا تسري على هذه الدورة — يُحسب بسياسة الشركة ورصيدها
        // (بلا مساس بتراكمي المعاملة؛ يسري من أول دورة بعد تاريخها).
        if (!treatment.IsActive ||
            (profile?.TaxTreatmentEffectiveFrom is { } effectiveFrom && effectiveFrom > asOf))
            return (null, companyTaxPolicy, null, null);
        if (treatment.CalculationMethod == PayrollTaxTreatmentMethods.Brackets)
        {
            var policy = await _statutory.GetTaxPolicyByCodeAsync(
                    treatment.TaxPolicyCode!.Trim(), asOf, ct)
                ?? throw new InvalidOperationException(
                    $"PAYROLL_TAX_POLICY_NOT_FOUND: employee {employee.NameAr} ({employee.Code}) " +
                    $"treatment '{code}' points to missing tax policy '{treatment.TaxPolicyCode}'.");
            // علم التقريب يُثريه المستودع هنا لأن قراءة السياسة بالكود لا تحمله بعد.
            policy.RoundDownTo10 = await _statutory.GetTaxPolicyRoundDownTo10Async(policy.Id, ct);
            return (treatment, policy, policy.Id, treatment.Id);
        }
        return (treatment, null, null, treatment.Id);
    }

    private async Task<string?> SkipReasonAsync(Employee employee, PayrollRun run, CancellationToken ct)
    {
        // المنتهية خدمته أولاً: ملف Terminated (ومعه IsActive=false بعد اعتماد تسوية)
        // يُسجَّل PAYROLL_EMPLOYEE_TERMINATED لا NOT_ACTIVE — البند (5).
        var profile = await _foundation.GetProfileAsync(employee.Id, ct);
        if (profile?.Status == PayrollEmployeeStatuses.Terminated) return "PAYROLL_EMPLOYEE_TERMINATED";
        if (!employee.IsActive) return "PAYROLL_EMPLOYEE_NOT_ACTIVE";
        // نطاق الدورة (البند 7): موظف فرع آخر يُستبعد ويُسجَّل في سجل التخطي —
        // والموظف بلا فرع يبقى داخل النطاق (نفس دلالة ListActiveOptionsAsync
        // حيث branch_id = NULL تعني كل الفروع). والدورات القديمة (BranchId = NULL)
        // تحتفظ بالسلوك الحالي بلا قيد.
        if (run.BranchId is { } runBranch && employee.BranchId is { } employeeBranch
            && employeeBranch != runBranch)
            return "PAYROLL_EMPLOYEE_OUT_OF_RUN_BRANCH";
        if (profile is null) return "PAYROLL_EMPLOYEE_PROFILE_MISSING";
        if (profile.Status == PayrollEmployeeStatuses.Suspended) return "PAYROLL_EMPLOYEE_SUSPENDED";
        if (profile.ServiceEndDate is { } end && end < run.SalaryFrom) return "PAYROLL_EMPLOYEE_SERVICE_ENDED";
        if (profile.Status != PayrollEmployeeStatuses.Approved) return "PAYROLL_EMPLOYEE_NOT_APPROVED";
        // نطاق المجموعة (البندان 6+7): الدورة المحددة بمجموعة تُحسب لأعضاء
        // المجموعة فقط داخل فرع الدورة — والموظف بلا مجموعة يُستبعد منها.
        if (run.GroupId is { } groupId && profile.PayrollGroupId != groupId)
            return "PAYROLL_EMPLOYEE_OUT_OF_RUN_GROUP";
        return null;
    }

    private async Task<PayrollRun> TransitionAsync(PayrollRun run, string target, CancellationToken ct)
    {
        if (!await _runs.UpdateStatusAsync(run.Id, run.Version, target, ct))
            throw new InvalidOperationException("The payroll run was changed by another user.");
        run.Status = target;
        run.Version++;
        return run;
    }

    private Task AddIssueAsync(Guid runId, string severity, string code, string message, CancellationToken ct) =>
        _runs.AddIssueAsync(new PayrollRunIssue
        {
            Id = Guid.NewGuid(), PayrollRunId = runId, Severity = severity, Code = code, Message = message
        }, ct);
}
