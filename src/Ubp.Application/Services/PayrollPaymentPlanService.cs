using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// المرحلة 3 (0288) — خطة تقسيم طرق سداد الدورة لكل موظف: سطور بمبلغ
/// وطريقة محددة صراحة (لا تُفترض طريقة أبداً) وعمولة تحويل مدخلة من
/// الشاشة تدخل الصرف والقيد عند تنفيذ الصرف الجماعي. مجموع سطور
/// الموظف لا يتجاوز صافيه في الدورة.
/// </summary>
public sealed class PayrollPaymentPlanService
{
    private readonly IPayrollValidationRepository _repo;
    private readonly IPayrollRunRepository _runs;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;

    public PayrollPaymentPlanService(IPayrollValidationRepository repo,
        IPayrollRunRepository runs, PermissionService permissions,
        PayrollAuditWriter audit)
    {
        _repo = repo; _runs = runs; _permissions = permissions; _audit = audit;
    }

    public Task<IReadOnlyList<PayrollPaymentPlanLine>> ListAsync(Guid runId,
        CancellationToken ct = default) => _repo.ListPlanLinesAsync(runId, ct);

    public async Task<Guid> SaveAsync(PayrollPaymentPlanLine line, ActorContext actor,
        CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Edit, ct)
            && !await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Pay, ct))
            throw new ForbiddenException();
        if (string.IsNullOrWhiteSpace(line.MethodCode) || line.Amount <= 0
            || line.TransferFee < 0)
            throw new ValidationAppException("validation.payroll_payment_plan_line");
        var run = await _runs.GetAsync(line.PayrollRunId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (run.Status is PayrollRunStatuses.Paid or PayrollRunStatuses.Closed
            or PayrollRunStatuses.Cancelled)
            throw new ValidationAppException("validation.payroll_payment_plan_locked");
        var result = await _runs.GetResultAsync(line.PayrollRunId, line.EmployeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_result_not_found");
        var others = (await _repo.ListPlanLinesAsync(line.PayrollRunId, ct))
            .Where(x => x.EmployeeId == line.EmployeeId && x.Id != line.Id)
            .Sum(x => x.Amount);
        if (others + line.Amount > Math.Max(result.NetAmount, 0) + 0.005m)
            throw new ValidationAppException("validation.payroll_payment_plan_exceeds_net",
                new Dictionary<string, string>
                {
                    ["net"] = result.NetAmount.ToString("0.00"),
                    ["planned"] = (others + line.Amount).ToString("0.00")
                });
        line.MethodCode = line.MethodCode.Trim();
        var id = await _repo.SavePlanLineAsync(line, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_payment_plan_lines", id.ToString(),
            "SAVE", null, new { line.PayrollRunId, line.EmployeeId, line.MethodCode,
                line.Amount, line.TransferFee }, ct);
        return id;
    }

    public async Task DeleteAsync(Guid id, ActorContext actor,
        CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Edit, ct)
            && !await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Pay, ct))
            throw new ForbiddenException();
        await _repo.DeletePlanLineAsync(id, ct);
        await _audit.WriteAsync(actor, "payroll_payment_plan_lines", id.ToString(),
            "DELETE", null, null, ct);
    }
}
