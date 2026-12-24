using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// جلسات الموظفين من نقطة البيع (0280): تُسجَّل فورًا على الشفت والفاتورة كحركة (مسودة)،
/// ولا يُرحَّل قيدها إلى الأستاذ إلا عند «اعتماد المراجعة» — نفس سلوك باقي حركات الشفت.
/// </summary>
public sealed class EmployeeSessionService
{
    private readonly IEmployeeSessionRepository _sessions;
    private readonly ITreasuryRepository _treasury;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly BranchLinkGuard? _branchLinks;

    public EmployeeSessionService(IEmployeeSessionRepository sessions,
        ITreasuryRepository treasury, PermissionService permissions, AuditService audit,
        SeniorVisibilityGuard? seniorGuard = null, BranchLinkGuard? branchLinks = null)
    {
        _sessions = sessions; _treasury = treasury; _permissions = permissions; _audit = audit;
        _seniorGuard = seniorGuard; _branchLinks = branchLinks;
    }

    /// <summary>حارس الإدارة العليا (0326): اختيار موظف محجوب مباشرة يُرفض كأنه غير موجود.</summary>
    private async Task EnsureEmployeeVisibleAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct)
    {
        if (_seniorGuard is not null)
            await _seniorGuard.EnsureVisibleAsync(actor, employeeId, ct: ct);
    }

    /// <summary>
    /// صلاحية جلسات الموظفين المستقلة (0352) تكفي وحدها للتسجيل والحذف،
    /// ومن معه إتمام البيع يبقى يعمل كما كان فلا ينكسر عمل الكاشير الحالي.
    /// </summary>
    private async Task RequireSessionPermissionAsync(ActorContext actor,
        CancellationToken ct)
    {
        if (await _permissions.HasAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.EmployeeSessions, ct))
            await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.EmployeeSessions, ct: ct);
        else
            await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.Checkout, ct: ct);
    }

    /// <summary>تسجيل جلسة موظف بصلاحية جلسات الموظفين المستقلة في نقطة البيع.</summary>
    public async Task<EmployeeSession> CreateAsync(ActorContext actor, EmployeeSessionInput input,
        CancellationToken ct = default)
    {
        await RequireSessionPermissionAsync(actor, ct);
        if (input.BranchId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        BranchScope.Ensure(actor, input.BranchId);
        await EnsureEmployeeVisibleAsync(actor, input.EmployeeId, ct);
        if (_branchLinks is not null)
            await _branchLinks.EnsureEmployeeLinkedAsync(input.EmployeeId, input.BranchId, ct);

        var session = await _sessions.CreateAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_sessions", session.Id.ToString(), "INSERT", null,
            new { session.DocNo, session.EmployeeName, session.ItemName, session.Quantity,
                  session.TotalAmount, session.AccountId, session.ShiftId,
                  session.MeteredAssetId, session.MeterUnits }, ct);
        return session;
    }

    /// <summary>أجهزة عداد فرع الشفت لخلية اختيار الجهاز في حوار الجلسة (0330).</summary>
    public async Task<IReadOnlyList<ExecutionMeterAsset>> MeterAssetsAsync(
        ActorContext actor, Guid branchId, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PosTerminal, ActionCodes.View, ct)
            && !await _permissions.HasAsync(actor, ScreenCodes.TreasuryShifts,
                ActionCodes.View, ct))
            throw new ForbiddenException();
        BranchScope.Ensure(actor, branchId);
        return await _sessions.MeterAssetsAsync(branchId, ct);
    }

    /// <summary>جلسات فاتورة نقطة البيع الحالية (قبل الحفظ) — تُعرض داخل جزء الفاتورة.</summary>
    public async Task<IReadOnlyList<EmployeeSession>> ListForCartAsync(ActorContext actor,
        Guid branchId, Guid cartToken, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal, ActionCodes.View,
            ct: ct);
        if (branchId == Guid.Empty || cartToken == Guid.Empty)
            return Array.Empty<EmployeeSession>();
        BranchScope.Ensure(actor, branchId);
        return await _sessions.ListForCartAsync(branchId, cartToken, ct);
    }

    /// <summary>جلسات الشفت — تُستخدم في تقرير الشفت وتعديل بياناته.</summary>
    public async Task<IReadOnlyList<EmployeeSession>> ListForShiftAsync(ActorContext actor,
        Guid shiftId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.View,
            ct: ct);
        var shift = await _treasury.GetShiftAsync(shiftId, ct)
                    ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, shift.BranchId);
        return await _sessions.ListForShiftAsync(shiftId, ct);
    }

    /// <summary>حذف جلسة مسودة (قبل الترحيل) — مع قيدها المسودة.</summary>
    public async Task<bool> DeleteAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        await RequireSessionPermissionAsync(actor, ct);
        var session = await _sessions.GetAsync(id, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, session.BranchId);

        var deleted = await _sessions.DeleteAsync(id, actor.UserId, ct);
        if (deleted)
            await _audit.WriteAsync(actor, "employee_sessions", id.ToString(), "DELETE",
                new { session.DocNo, session.EmployeeName, session.ItemName, session.TotalAmount },
                null, ct);
        return deleted;
    }

    /// <summary>ربط جلسات الفاتورة بالحجز الناتج بعد إتمام البيع (للتتبع على الفاتورة).</summary>
    public async Task<int> AttachToBookingAsync(ActorContext actor, Guid branchId,
        Guid cartToken, Guid bookingId, Guid customerId, CancellationToken ct = default)
    {
        await RequireSessionPermissionAsync(actor, ct);
        if (branchId == Guid.Empty || cartToken == Guid.Empty || bookingId == Guid.Empty)
            return 0;
        BranchScope.Ensure(actor, branchId);
        return await _sessions.AttachToBookingAsync(cartToken, bookingId, customerId, ct);
    }
}
