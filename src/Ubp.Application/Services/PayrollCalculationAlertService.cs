using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// «تنبيهات احتساب المرتبات» النصية التي يضيفها صاحب المشروع بنفسه
/// ويفعّلها/يعطّلها من شاشة إعداد المرتبات (0364). التنبيه للشركة كلها
/// أو لفرع معين؛ والمفعّلة تظهر في تاب «تنبيهاتي» بملاحظات الدورة عند
/// كل احتساب وإعادة احتساب (الزيادة التالية). لا أثر لها على محرك
/// الحساب ولا على ملاحظات الفحوصات الحالية.
/// </summary>
public sealed class PayrollCalculationAlertService
{
    private readonly IPayrollCalculationAlertRepository _repo;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;

    public PayrollCalculationAlertService(
        IPayrollCalculationAlertRepository repo,
        PermissionService permissions, PayrollAuditWriter audit)
    {
        _repo = repo; _permissions = permissions; _audit = audit;
    }

    private async Task RequireEditAsync(ActorContext actor, CancellationToken ct)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollSetup,
                ActionCodes.Edit, ct))
            throw new ForbiddenException();
    }

    public Task<IReadOnlyList<PayrollCalculationAlert>> ListAsync(
        CancellationToken ct = default) => _repo.ListAsync(ct);

    /// <summary>
    /// المفعّلة الظاهرة لدورة بفروعها — لتاب «تنبيهاتي» في الزيادة
    /// التالية: الشركة كلها دائماً، والفرع فقط لو ضمن فروع الدورة.
    /// </summary>
    public Task<IReadOnlyList<PayrollCalculationAlert>>
        ListEnabledForBranchesAsync(IReadOnlyCollection<Guid> branchIds,
            CancellationToken ct = default) =>
        _repo.ListEnabledForBranchesAsync(branchIds, ct);

    /// <summary>
    /// المفعّلة الظاهرة لدورة بعينها بفروعها — تاب «تنبيهاتي» في
    /// ملاحظات الدورة عند كل احتساب وإعادة احتساب.
    /// </summary>
    public Task<IReadOnlyList<PayrollCalculationAlert>>
        ListEnabledForRunAsync(Guid runId, CancellationToken ct = default) =>
        _repo.ListEnabledForRunAsync(runId, ct);

    public async Task<Guid> SaveAsync(PayrollCalculationAlert alert,
        ActorContext actor, CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        alert.Message = alert.Message?.Trim() ?? "";
        if (alert.Message.Length == 0)
            throw new ValidationAppException(
                "validation.payroll_alert_message_required");
        var isNew = alert.Id == Guid.Empty;
        var id = await _repo.SaveAsync(alert, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_calculation_alerts",
            id.ToString(), isNew ? "CREATE" : "UPDATE", null,
            new
            {
                alert.Message, alert.BranchId, alert.IsEnabled,
                alert.SortOrder
            }, ct);
        return id;
    }

    public async Task DeleteAsync(Guid id, ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        await _repo.DeleteAsync(id, ct);
        await _audit.WriteAsync(actor, "payroll_calculation_alerts",
            id.ToString(), "DELETE", null, null, ct);
    }
}
