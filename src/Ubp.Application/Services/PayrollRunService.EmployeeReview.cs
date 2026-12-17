using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>مراجعة حالة حساب الموظف داخل نفس الدورة (0312): تعليق وموافقة
/// وتجاوز تُحفظ على سجل الموظف في الدورة، بصلاحية التجاوز نفسها كملاحظات
/// الدورة، وبلا أي تغيير في الحساب أو مبالغه.</summary>
public sealed partial class PayrollRunService
{
    public Task CommentRunEmployeeAsync(Guid runId, Guid runEmployeeId, string? comment,
        ActorContext actor, CancellationToken ct = default) =>
        ReviewRunEmployeeAsync(runId, runEmployeeId, comment ?? "", null, null,
            "COMMENT", actor, ct);

    public Task ApproveRunEmployeeAsync(Guid runId, Guid runEmployeeId, bool approved,
        ActorContext actor, CancellationToken ct = default) =>
        ReviewRunEmployeeAsync(runId, runEmployeeId, null, approved, null,
            approved ? "APPROVE" : "UNAPPROVE", actor, ct);

    public Task OverrideRunEmployeeAsync(Guid runId, Guid runEmployeeId, bool overridden,
        ActorContext actor, CancellationToken ct = default) =>
        ReviewRunEmployeeAsync(runId, runEmployeeId, null, null, overridden,
            overridden ? "OVERRIDE" : "UNOVERRIDE", actor, ct);

    private async Task ReviewRunEmployeeAsync(Guid runId, Guid runEmployeeId,
        string? comment, bool? approved, bool? overridden, string action,
        ActorContext actor, CancellationToken ct)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns, ActionCodes.Override, ct) &&
            !await _permissions.HasAsync(actor, ScreenCodes.PayrollReviewApproval, ActionCodes.Override, ct))
            throw new ForbiddenException();
        if (!await _repository.SetRunEmployeeReviewAsync(runId, runEmployeeId,
                comment, approved, overridden, actor.UserId, ct))
            throw new ValidationAppException("validation.issue_not_found");
        await _audit.WriteAsync(actor, "payroll_run_employees", runEmployeeId.ToString(),
            action, null, new { run_id = runId, comment, approved, overridden }, ct);
    }
}
