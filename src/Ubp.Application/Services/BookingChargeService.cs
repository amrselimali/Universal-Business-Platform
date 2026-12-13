using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تحميل جلسة محجوزة على موظف / على حساب (0283): مصدرا سداد غير نقديين بجانب الخزينة،
/// بصلاحيتين منفصلتين (تحميل موظف/حساب) تُقبلان على أيٍّ من شاشتَي «تحصيلات مستحقة»
/// و«الخدمات المحجوزة». المسودة قابلة للتعديل/الإلغاء حتى اعتماد الشفت، وبعد الترحيل
/// التسوية من المرتب فقط (شاشة السلف/محرك المرتبات).
/// </summary>
public sealed class BookingChargeService
{
    private readonly IBookingChargeRepository _charges;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public BookingChargeService(IBookingChargeRepository charges,
        PermissionService permissions, AuditService audit)
    {
        _charges = charges; _permissions = permissions; _audit = audit;
    }

    private static string ActionFor(string? kind) =>
        string.Equals(kind, BookingChargeKinds.Account, StringComparison.OrdinalIgnoreCase)
            ? ActionCodes.ChargeToAccount
            : ActionCodes.ChargeToEmployee;

    /// <summary>المنح على أي الشاشتين يكفي، وإلا Forbidden.</summary>
    private async Task RequireChargeAsync(ActorContext actor, string action,
        CancellationToken ct)
    {
        if (await _permissions.HasAsync(actor, ScreenCodes.SalesDueCollections, action, ct)
            || await _permissions.HasAsync(actor, ScreenCodes.Reservations, action, ct))
            return;
        throw new ForbiddenException();
    }

    private async Task RequireReadAsync(ActorContext actor, CancellationToken ct)
    {
        foreach (var screen in new[] { ScreenCodes.SalesDueCollections,
                                       ScreenCodes.Reservations })
        foreach (var action in new[] { ActionCodes.View, ActionCodes.ChargeToEmployee,
                                       ActionCodes.ChargeToAccount })
            if (await _permissions.HasAsync(actor, screen, action, ct)) return;
        throw new ForbiddenException();
    }

    public async Task<BookingCharge> CreateAsync(ActorContext actor, BookingChargeInput input,
        CancellationToken ct = default)
    {
        await RequireChargeAsync(actor, ActionFor(input.ChargeKind), ct);
        if (input.BranchId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        BranchScope.Ensure(actor, input.BranchId);

        BookingCharge charge;
        try { charge = await _charges.CreateAsync(input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "booking_charges", charge.Id.ToString(), "INSERT", null,
            new
            {
                charge.DocNo, charge.BookingId, charge.CustomerId, charge.ChargeKind,
                charge.EmployeeId, charge.EmployeeChargeType, charge.DebitAccountId,
                charge.Amount, charge.ShiftId, charge.JournalEntryId
            }, ct);
        return charge;
    }

    /// <summary>تعديل مسودة: بصلاحية نوع التحميل، والتبديل بين النوعين يتطلب صلاحيتيهما.</summary>
    public async Task<BookingCharge> UpdateAsync(ActorContext actor, Guid id,
        BookingChargeInput input, CancellationToken ct = default)
    {
        var existing = await _charges.GetAsync(id, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, existing.BranchId);
        await RequireChargeAsync(actor, ActionFor(existing.ChargeKind), ct);
        if (!string.Equals(existing.ChargeKind, input.ChargeKind,
                StringComparison.OrdinalIgnoreCase))
            await RequireChargeAsync(actor, ActionFor(input.ChargeKind), ct);

        BookingCharge charge;
        try { charge = await _charges.UpdateAsync(id, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "booking_charges", id.ToString(), "UPDATE",
            new { existing.ChargeKind, existing.EmployeeId, existing.Amount },
            new { charge.ChargeKind, charge.EmployeeId, charge.EmployeeChargeType,
                  charge.DebitAccountId, charge.Amount }, ct);
        return charge;
    }

    public async Task<BookingCharge> CancelAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        var existing = await _charges.GetAsync(id, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, existing.BranchId);
        await RequireChargeAsync(actor, ActionFor(existing.ChargeKind), ct);

        BookingCharge charge;
        try { charge = await _charges.CancelAsync(id, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "booking_charges", id.ToString(), "UPDATE",
            new { existing.DocNo, existing.ChargeKind, existing.Amount, existing.Status },
            new { charge.Status }, ct);
        return charge;
    }

    public async Task<BookingCharge> GetAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        await RequireReadAsync(actor, ct);
        var charge = await _charges.GetAsync(id, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, charge.BranchId);
        return charge;
    }

    public async Task<IReadOnlyList<BookingCharge>> ListForBookingAsync(ActorContext actor,
        Guid branchId, Guid bookingId, CancellationToken ct = default)
    {
        await RequireReadAsync(actor, ct);
        BranchScope.Ensure(actor, branchId);
        return await _charges.ListForBookingAsync(bookingId, ct);
    }

    /// <summary>سقف التحميل المتاح على حجز — لعرضه في حوار السداد قبل الإنشاء.</summary>
    public async Task<BookingChargeableInfo> GetChargeableAsync(ActorContext actor,
        Guid branchId, Guid bookingId, CancellationToken ct = default)
    {
        await RequireReadAsync(actor, ct);
        BranchScope.Ensure(actor, branchId);
        return await _charges.GetChargeableAsync(branchId, bookingId, ct);
    }
}
