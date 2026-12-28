using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تعديل موحّد لبيانات الشفت من تقرير الشفت: اليوزر العادي يعدّل مسودات الشفت **المفتوحة**،
/// والمحاسب يعدّل ما لم يُرحَّل (شفت مُغلقة بانتظار المراجعة). يعدّل المستند الأصلي بكل آثاره.
/// </summary>
public sealed class ShiftEditService
{
    private readonly IShiftEditRepository _repo;
    private readonly ITreasuryRepository _treasury;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly SeniorVisibilityGuard? _seniorGuard;

    public ShiftEditService(IShiftEditRepository repo, ITreasuryRepository treasury,
        PermissionService permissions, AuditService audit,
        SeniorVisibilityGuard? seniorGuard = null)
    {
        _repo = repo; _treasury = treasury; _permissions = permissions; _audit = audit;
        _seniorGuard = seniorGuard;
    }

    /// <summary>حارس الإدارة العليا (0326): اختيار موظف محجوب مباشرة يُرفض كأنه غير موجود.</summary>
    private async Task EnsureEmployeeVisibleAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct)
    {
        if (_seniorGuard is not null)
            await _seniorGuard.EnsureVisibleAsync(actor, employeeId, ct: ct);
    }

    public async Task<IReadOnlyList<ShiftEditableLine>> ListAsync(ActorContext actor, Guid shiftId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.View, ct: ct);
        return await _repo.ListEditableAsync(shiftId, ct);
    }

    public async Task<ShiftEditOutcome> ApplyAsync(ActorContext actor, ShiftLineEditInput input,
        CancellationToken ct = default)
    {
        var isExecution = input.EntityType == "booking_execution";
        if (isExecution)
        {
            // صلاحية مستقلة لتعديل الخدمات المنفذة؛ لا تشترط حالة الشفت أو مسودة التنفيذ.
            await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
                ActionCodes.EditExecuted, ct: ct);
        }
        else
        {
            await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Edit,
                ct: ct);
        }
        var shift = await _treasury.GetShiftAsync(input.ShiftId, ct)
                    ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, shift.BranchId);

        if (!isExecution && input.EntityType != "employee_session" && !shift.IsOpen)
        {
            // بعد الإغلاق: فقط المحاسب (اعتماد المراجعة) وقبل الترحيل.
            await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Approve,
                ct: ct);
            if (!shift.IsPendingReview)
                throw new ValidationAppException("validation.shift_edit_locked");
        }

        // تغيير موظف السطر إلى محجوب يُرفض؛ إبقاء موظفه الحالي كما هو مسموح (0326).
        if (input.Field == "employee"
            && Guid.TryParse(input.NewValue, out var newEmployeeId)
            && newEmployeeId != Guid.Empty)
        {
            var line = (await _repo.ListEditableAsync(input.ShiftId, ct))
                .FirstOrDefault(l => l.DocId == input.DocId && l.LineId == input.LineId);
            if (line?.EmployeeId != newEmployeeId)
                await EnsureEmployeeVisibleAsync(actor, newEmployeeId, ct);
        }

        var outcome = await _repo.ApplyAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "shift_edits", input.DocId.ToString(), "UPDATE",
            outcome.AuditOldCustomer is null ? null
                : new { Customer = outcome.AuditOldCustomer },
            new
            {
                input.EntityType, input.LineId, input.Field, input.NewValue, input.Note,
                Customer = outcome.AuditNewCustomer
            }, ct);
        return outcome;
    }

    /// <summary>
    /// حذف سطر من مستندات الشفت (وليس تعديله): يُشترط عدم وجود تنفيذ أو حركة على السطر،
    /// وسطور المستندات تُحذف في المسودة فقط. السطر يُحذف من المصدر فيختفي من كل الشاشات.
    /// </summary>
    public async Task<ShiftLineDeleteResult> DeleteAsync(ActorContext actor,
        ShiftLineDeleteInput input, CancellationToken ct = default)
    {
        var isExecution = input.EntityType == "booking_execution";
        if (isExecution)
            await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
                ActionCodes.EditExecuted, ct: ct);
        else
            await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
                ActionCodes.Edit, ct: ct);
        var shift = await _treasury.GetShiftAsync(input.ShiftId, ct)
                    ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, shift.BranchId);

        if (!isExecution && input.EntityType != "employee_session" && !shift.IsOpen)
        {
            await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Approve,
                ct: ct);
            if (!shift.IsPendingReview)
                throw new ValidationAppException("validation.shift_edit_locked");
        }

        var result = await _repo.DeleteLineAsync(input, actor.UserId, ct);
        foreach (var voucherId in result.ImmediatePostVoucherIds)
            await _treasury.PostVoucherAsync(voucherId, actor.UserId, ct);
        await _audit.WriteAsync(actor, "shift_edits", input.DocId.ToString(), "DELETE",
            new { input.EntityType, input.LineId, input.Note },
            new { result.DocumentDeleted }, ct);
        return result;
    }
}
