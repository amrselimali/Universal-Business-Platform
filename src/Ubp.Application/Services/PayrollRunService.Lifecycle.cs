using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>دورة المرتبات — جزء الإغلاق والدورة. الصنف partial: كل جزء يخص مسؤولية واحدة.</summary>
public sealed partial class PayrollRunService
{
    /// <summary>إغلاق الفترة بعد الصرف: يمنع التعديل المباشر ويحوّل أي تغيير لاحق إلى تسوية (بند 15.5).</summary>
    public async Task<PayrollRun> CloseAsync(Guid runId, int expectedVersion, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureActionAsync(actor, ActionCodes.Close, ct);
        var run = await _repository.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (run.Version != expectedVersion)
            throw new ConflictException("payroll.run.version_conflict");
        if (run.Status is not (PayrollRunStatuses.Paid or PayrollRunStatuses.PartiallyPaid))
            throw new ValidationAppException("validation.run_not_closable");
        // توحيد آلة الحالات: الانتقال عبر Workflow.Transition (PartiallyPaid → Closed
        // أُضيف إلى Allowed في البند 2؛ وPaid → Closed كان موجوداً).
        _workflow.Transition(run.Status, PayrollRunStatuses.Closed,
            await _repository.ListIssuesAsync(runId, ct));
        if (!await _repository.UpdateStatusAsync(runId, expectedVersion, PayrollRunStatuses.Closed, ct))
            throw new ConflictException("payroll.run.version_conflict");
        await _audit.WriteAsync(actor, "payroll_runs", runId.ToString(), "CLOSE",
            new { status = run.Status }, new { status = PayrollRunStatuses.Closed }, ct);
        run.Status = PayrollRunStatuses.Closed;
        run.Version++;
        return run;
    }

    private async Task EnsureActionAsync(ActorContext actor, string action, CancellationToken ct)
    {
        if (await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns, action, ct)) return;
        if (action == ActionCodes.Approve &&
            await _permissions.HasAsync(actor, ScreenCodes.PayrollReviewApproval, ActionCodes.Approve, ct))
            return;
        throw new ForbiddenException();
    }

    private static string ActionFor(string targetStatus) => targetStatus switch
    {
        PayrollRunStatuses.Calculating => ActionCodes.Calculate,
        PayrollRunStatuses.UnderReview => ActionCodes.Edit,
        PayrollRunStatuses.Approved => ActionCodes.Approve,
        PayrollRunStatuses.Posted => ActionCodes.Post,
        PayrollRunStatuses.Paid or PayrollRunStatuses.PartiallyPaid => ActionCodes.Pay,
        PayrollRunStatuses.Cancelled or PayrollRunStatuses.Closed => ActionCodes.Close,
        _ => ActionCodes.Edit
    };
}
