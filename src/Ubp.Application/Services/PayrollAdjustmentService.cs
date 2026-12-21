using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تسويات المرتبات (0303): مسودة → معتمد → محسوب (برقم الدورة فلا تتكرر)، أو
/// معتمد → ملغى. البند إلزامي (هو الذي يحدد نوع التسوية وسطرها في الكشف)، والسبب
/// إلزامي، والموظف يُحدَّد بالاسم مع الكود مع بعض لا بالكود وحده.
/// </summary>
public sealed class PayrollAdjustmentService
{
    private readonly IPayrollOperationsRepository _operations;
    private readonly IEmployeeRepository _employees;
    private readonly IPayrollConfigurationRepository _configuration;
    private readonly PermissionService _permissions;
    private readonly SeniorVisibilityGuard? _seniorGuard;

    public PayrollAdjustmentService(IPayrollOperationsRepository operations,
        IEmployeeRepository employees, IPayrollConfigurationRepository configuration,
        PermissionService permissions, SeniorVisibilityGuard? seniorGuard = null)
    {
        _operations = operations;
        _employees = employees;
        _configuration = configuration;
        _permissions = permissions;
        _seniorGuard = seniorGuard;
    }

    // رفض مباشر لتسوية موظف محجوب كغير موجودة (0326).
    private Task EnsureNotHiddenAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct) => PayrollSeniorVisibility.EnsureNotHiddenAsync(
            _seniorGuard, _employees, actor, employeeId, ct);

    public Task<IReadOnlyList<PayrollAdjustment>> ListAsync(PayrollAdjustmentFilter filter,
        CancellationToken ct = default) => _operations.ListAdjustmentsAsync(filter, ct);

    /// <summary>سجل تدقيق تسوية واحدة — بصلاحية عرض الشاشة.</summary>
    public async Task<IReadOnlyList<PayrollAdjustmentAuditRow>> AuditAsync(Guid id,
        ActorContext actor, CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.View, ct);
        var current = await LoadAsync(id, ct);
        await EnsureNotHiddenAsync(actor, current.EmployeeId, ct);
        return await _operations.ListAdjustmentAuditAsync(id, ct);
    }

    public async Task<Guid> CreateAsync(PayrollAdjustment draft, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Create, ct);
        await EnsureNotHiddenAsync(actor, draft.EmployeeId, ct);
        await ValidateAsync(draft, ct);
        draft.Status = PayrollAdjustmentStatuses.Draft;
        return await _operations.CreateAdjustmentAsync(draft, actor.UserId, ActorName(actor), ct);
    }

    /// <summary>تعديل مسودة فقط: المعتمد أو المحسوب أو الملغى لا يُعدَّل.</summary>
    public async Task<bool> UpdateAsync(PayrollAdjustment draft, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Edit, ct);
        var current = await LoadAsync(draft.Id, ct);
        await EnsureNotHiddenAsync(actor, current.EmployeeId, ct);
        await EnsureNotHiddenAsync(actor, draft.EmployeeId, ct);
        if (!PayrollAdjustmentStatuses.IsDraft(current.Status))
            throw new ValidationAppException("validation.payroll_adjustment_draft_only");
        await ValidateAsync(draft, ct);
        return await _operations.UpdateAdjustmentAsync(draft, actor.UserId, ActorName(actor), ct);
    }

    public async Task<bool> DeleteAsync(Guid id, ActorContext actor, CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Delete, ct);
        var current = await LoadAsync(id, ct);
        await EnsureNotHiddenAsync(actor, current.EmployeeId, ct);
        // المسودة والملغاة فقط: المعتمدة تُلغى أولاً، والمحسوبة لا تُحذف أبداً.
        if (!PayrollAdjustmentStatuses.IsDraft(current.Status)
            && !PayrollAdjustmentStatuses.IsCancelled(current.Status))
            throw new ValidationAppException(
                "validation.payroll_adjustment_delete_draft_or_cancelled_only");
        return await _operations.DeleteAdjustmentAsync(id, actor.UserId, ActorName(actor), ct);
    }

    public async Task<bool> ApproveAsync(Guid id, ActorContext actor, CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Approve, ct);
        var current = await LoadAsync(id, ct);
        await EnsureNotHiddenAsync(actor, current.EmployeeId, ct);
        if (!PayrollAdjustmentStatuses.IsDraft(current.Status))
            throw new ValidationAppException("validation.payroll_adjustment_approve_draft_only");
        // إعادة التحقق عند الاعتماد: البند والسبب شرطا الحساب، والموظف مطابقة اسم+كود.
        await ValidateAsync(current, ct);
        return await _operations.ApproveAdjustmentAsync(id, actor.UserId, ActorName(actor), ct);
    }

    /// <summary>إلغاء معتمد قبل الحساب فقط؛ المحسوبة تُعاد بالدورة التي حسبتها.</summary>
    public async Task<bool> CancelAsync(Guid id, ActorContext actor, CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Approve, ct);
        var current = await LoadAsync(id, ct);
        await EnsureNotHiddenAsync(actor, current.EmployeeId, ct);
        if (!PayrollAdjustmentStatuses.IsApproved(current.Status))
            throw new ValidationAppException("validation.payroll_adjustment_cancel_approved_only");
        return await _operations.CancelAdjustmentAsync(id, actor.UserId, ActorName(actor), ct);
    }

    private async Task<PayrollAdjustment> LoadAsync(Guid id, CancellationToken ct) =>
        await _operations.GetAdjustmentAsync(id, ct)
        ?? throw new ValidationAppException("validation.payroll_adjustment_not_found");

    /// <summary>التحقق قبل الحفظ/الاعتماد: سبب، مبلغ، تاريخ، بند إلزامي، وموظف مطابق بالاسم والكود.</summary>
    private async Task ValidateAsync(PayrollAdjustment draft, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(draft.Reason))
            throw new ValidationAppException("validation.payroll_adjustment_reason_required");
        if (draft.Amount == 0m)
            throw new ValidationAppException("validation.payroll_adjustment_amount_required");
        if (draft.EffectiveDate == default)
            throw new ValidationAppException("validation.payroll_adjustment_date_required");
        if (draft.PayrollItemId is not { } itemId)
            throw new ValidationAppException("validation.payroll_adjustment_item_required");
        var items = await _configuration.ListItemsAsync(true, ct);
        if (items.All(x => x.Id != itemId))
            throw new ValidationAppException("validation.payroll_adjustment_item_required");

        var employee = await _employees.GetAsync(draft.EmployeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_adjustment_employee_required");
        // مطابقة الاسم مع الكود مع بعض: الكود وحده لا يحدد الموظف في نقل بياناته.
        if (!string.IsNullOrWhiteSpace(draft.EmployeeCode)
            && (!string.Equals(employee.Code?.Trim(), draft.EmployeeCode.Trim(),
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(employee.NameAr?.Trim(), draft.EmployeeNameAr?.Trim(),
                    StringComparison.Ordinal)))
            throw new ValidationAppException("validation.payroll_adjustment_employee_mismatch");
        draft.EmployeeCode = employee.Code;
        draft.EmployeeNameAr = employee.NameAr;
    }

    private async Task EnsureAsync(ActorContext actor, string action, CancellationToken ct)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollAdjustments, action, ct))
            throw new ForbiddenException();
    }

    private static string ActorName(ActorContext actor) =>
        string.IsNullOrWhiteSpace(actor.Name) ? actor.Username : actor.Name!;
}
