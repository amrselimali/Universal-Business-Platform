using Microsoft.Extensions.Logging;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// الحجوزات: الالتزام بلا قيد محاسبي (D2)، التأكيد يحجز المتاح عند تفعيل الإعداد (D21)،
/// والتنفيذ يحدّث الكميات المنجزة ويولّد التكلفة.
/// </summary>
public sealed partial class BookingService
{
    private readonly IBookingRepository _bookings;
    private readonly IReservationRepository _reservations;
    private readonly ISettingsService _settings;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly BranchLinkGuard? _branchLinks;
    private readonly ILogger<BookingService>? _logger;

    public BookingService(IBookingRepository bookings, ISettingsService settings,
        PermissionService permissions, AuditService audit, IReservationRepository reservations,
        SeniorVisibilityGuard? seniorGuard = null, BranchLinkGuard? branchLinks = null,
        ILogger<BookingService>? logger = null)
    {
        _bookings = bookings; _settings = settings; _permissions = permissions; _audit = audit;
        _reservations = reservations; _seniorGuard = seniorGuard; _branchLinks = branchLinks;
        _logger = logger;
    }

    /// <summary>حارس الإدارة العليا (0326): اختيار موظف محجوب مباشرة يُرفض كأنه غير موجود.</summary>
    private async Task EnsureEmployeeVisibleAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct)
    {
        if (_seniorGuard is not null)
            await _seniorGuard.EnsureVisibleAsync(actor, employeeId, ct: ct);
    }

    /// <summary>
    /// فحص موظفي مدخل الحجز (المسؤول وبنود الجلسات) مع استثناء من كان مسجلاً
    /// أصلاً على الحجز عند التعديل — لا إعادة إسناد قسرية للمحجوب (0326).
    /// </summary>
    private async Task EnsureBookingEmployeesVisibleAsync(ActorContext actor,
        BookingInput input, Booking? existing, CancellationToken ct)
    {
        var already = new HashSet<Guid>();
        if (existing?.AssignedEmployeeId is { } assigned) already.Add(assigned);
        if (existing is not null)
            foreach (var line in existing.Lines)
                if (line.EmployeeId is { } lineEmployee) already.Add(lineEmployee);
        var picked = new List<Guid?>();
        picked.Add(input.AssignedEmployeeId);
        picked.AddRange(input.Lines.Select(l => l.EmployeeId));
        foreach (var employeeId in picked
                     .Where(id => id is { } e && e != Guid.Empty)
                     .Select(id => id!.Value).Distinct())
            if (!already.Contains(employeeId))
            {
                await EnsureEmployeeVisibleAsync(actor, employeeId, ct);
                // موعد/حجز في فرع غير مرتبط بالموظف يُرفض — 0327.
                if (_branchLinks is not null)
                    await _branchLinks.EnsureEmployeeLinkedAsync(
                        employeeId, input.BranchId, ct);
            }
    }

    public async Task<PagedResult<Booking>> ListAsync(ActorContext actor, BookingFilter filter,
        PageRequest request, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings, ActionCodes.View, ct: ct);
        if (filter.BranchId is { } branchId) BranchScope.Ensure(actor, branchId);
        else if (filter.BranchIds.Count > 0) filter.BranchIds = BranchScope.Resolve(actor, filter.BranchIds);
        else if (!actor.IsSuperAdmin) filter.BranchIds = actor.AllowedBranchIds;
        return await _bookings.ListAsync(filter, request, ct);
    }

    public async Task<Booking> GetAsync(ActorContext actor, Guid id, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings, ActionCodes.View, ct: ct);
        return await _bookings.GetAsync(id, ct) ?? throw new NotFoundAppException();
    }

    public async Task<Booking> CreateAsync(ActorContext actor, BookingInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings, ActionCodes.Create, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        ValidateExpiry(input);
        if (input.StartsAt is not null && input.Lines.Count == 0) EnsureBookingArea(input);
        await ApplySelfieDefaultAsync(input, ct);
        await EnsureBookingEmployeesVisibleAsync(actor, input, null, ct);
        var id = Guid.CreateVersion7();
        try { await _bookings.CreateDraftAsync(id, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        var booking = await _bookings.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "bookings", id.ToString(), "INSERT", null, booking, ct);
        return booking;
    }

    /// <summary>جلسة سيلفي: المسؤول هو الدكتور الافتراضي من الإعدادات العامة، غير قابل للتعديل.</summary>
    private async Task ApplySelfieDefaultAsync(BookingInput input, CancellationToken ct)
    {
        if (!input.IsSelfie) return;
        var settings = await _settings.GetAsync(ct);
        if (settings.SelfieDefaultEmployeeId is { } doctor)
            input.AssignedEmployeeId = doctor;
    }

    /// <summary>المنطقة (حقل ملاحظات حجز الموعد سابقاً) إجبارية لتسجيل حجز الموعد.</summary>
    private static void EnsureBookingArea(BookingInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Notes))
            throw new ValidationAppException("validation.booking_area_required");
        input.Notes = input.Notes.Trim();
    }

    /// <summary>الدكتور الافتراضي لجلسات السيلفي لعرضه مقفلاً في خلية المسؤول عند تعليم «جلسة سيلفي».</summary>
    public async Task<Employee?> SelfieDefaultEmployeeAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings, ActionCodes.View, ct: ct);
        return await _bookings.SelfieDefaultEmployeeAsync(ct);
    }

    /// <summary>موعد جلسة لعميل (مسودة بلا بنود) من شاشة المتابعات أو حوار العملاء الخاملين.</summary>
    public async Task<Booking> CreateSessionAsync(ActorContext actor, BookingInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings, ActionCodes.Create,
            ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        ValidateExpiry(input);
        EnsureBookingArea(input);
        await ApplySelfieDefaultAsync(input, ct);
        await EnsureBookingEmployeesVisibleAsync(actor, input, null, ct);

        var id = Guid.CreateVersion7();
        try { await _bookings.CreateSessionDraftAsync(id, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        var booking = await _bookings.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "bookings", id.ToString(), "INSERT", null, booking, ct);
        return booking;
    }

    public async Task<Booking> UpdateAsync(ActorContext actor, Guid id, int version,
        BookingInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings, ActionCodes.Edit, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        ValidateExpiry(input);
        var existing = await _bookings.GetAsync(id, ct);
        if (existing?.Source == BookingSources.Appointment) EnsureBookingArea(input);
        await ApplySelfieDefaultAsync(input, ct);
        await EnsureBookingEmployeesVisibleAsync(actor, input, existing, ct);
        Booking booking;
        try { booking = await _bookings.UpdateDraftAsync(id, version, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        await _audit.WriteAsync(actor, "bookings", id.ToString(), "UPDATE", null, booking, ct);
        return booking;
    }

    /// <summary>تأكيد الحجز: يرقّم المستند ويحجز المتاح حسب الإعداد.</summary>
    public async Task<Booking> ConfirmAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings, ActionCodes.Confirm, ct: ct);
        var settings = await _settings.GetAsync(ct);
        Booking booking;
        try { booking = await _bookings.ConfirmAsync(id, actor.UserId, settings.ReserveStockOnBooking, ct); }
        catch (PostgresException ex)
        { throw DbErrorMapper.Map(ex, _logger, "confirm_booking", id); }

        await _audit.WriteAsync(actor, "bookings", id.ToString(), "UPDATE",
            new { status = BookingStatuses.Draft }, new { booking.Status, booking.DocNo }, ct);
        return booking;
    }

    public async Task<Booking> CancelAsync(ActorContext actor, Guid id, string reason,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings, ActionCodes.CancelEntry,
            ct: ct);
        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationAppException("validation.cancel_reason_required");

        Booking booking;
        try { booking = await _bookings.CancelAsync(id, reason, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "bookings", id.ToString(), "UPDATE",
            new { status = BookingStatuses.Confirmed }, new { status = booking.Status, reason }, ct);
        return booking;
    }

    public async Task<Booking> AssignAsync(ActorContext actor, Guid id, Guid employeeId,
        string role, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings,
            ActionCodes.AssignOthers, ct: ct);
        await EnsureEmployeeVisibleAsync(actor, employeeId, ct);
        Booking booking;
        try { booking = await _bookings.AssignEmployeeAsync(id, employeeId, role, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        await _audit.WriteAsync(actor, "booking_assignments", id.ToString(), "INSERT", null,
            new { employeeId, role }, ct);
        return booking;
    }

    /// <summary>
    /// إسناد الموظف المسؤول من إجراءات تعديل الحجز: بلا دور ظاهر — الموظف المختار يصبح
    /// الموظف المسؤول افتراضياً. تُحفظ القيمة التاريخية <c>owner</c> في سجل الإسناد فقط.
    /// </summary>
    public async Task<Booking> AssignResponsibleEmployeeAsync(ActorContext actor, Guid id,
        Guid employeeId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings,
            ActionCodes.AssignOthers, ct: ct);
        var booking = await _bookings.GetAsync(id, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, booking.BranchId);
        if (employeeId != booking.AssignedEmployeeId)
            await EnsureEmployeeVisibleAsync(actor, employeeId, ct);

        Booking updated;
        try
        {
            updated = await _bookings.AssignResponsibleEmployeeAsync(id, employeeId, actor.UserId, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "booking_assignments", id.ToString(), "INSERT",
            new { employeeId = booking.AssignedEmployeeId },
            new { employeeId, role = "owner", responsible = true }, ct);
        return updated;
    }

    public async Task<decimal> AvailableAsync(ActorContext actor, Guid itemId, Guid warehouseId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings, ActionCodes.View, ct: ct);
        return await _bookings.AvailableAsync(itemId, warehouseId, ct);
    }

    /// <summary>تمديد صلاحية العرض من شاشة الحجوزات (بلا لمس الكميات أو القيود).</summary>
    public async Task<Booking> ExtendExpiryAsync(ActorContext actor, Guid id,
        DateTimeOffset newExpiry, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesBookings,
            ActionCodes.ExtendReservation, ct: ct);
        if (newExpiry.UtcDateTime.Date < DateTimeOffset.UtcNow.Date)
            throw new ValidationAppException("validation.booking_expiry_invalid");
        var booking = await _bookings.GetAsync(id, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, booking.BranchId);
        if (booking.Status is BookingStatuses.Completed or BookingStatuses.Cancelled)
            throw new ValidationAppException("validation.booking_not_extendable");

        try { await _bookings.ExtendAsync(id, newExpiry, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        var updated = await _bookings.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _reservations.InsertAdjustmentAsync(id, null, ReservationAdjustmentKinds.Extend,
            0, 0, null, null, $"تمديد إلى {newExpiry:yyyy-MM-dd}", actor.UserId, ct);
        await _audit.WriteAsync(actor, "bookings", id.ToString(), "UPDATE",
            new { expiresAt = booking.ExpiresAt }, new { expiresAt = updated.ExpiresAt }, ct);
        return updated;
    }

    private static void ValidateExpiry(BookingInput input)
    {
        if (input.ExpiresAt is { } expiry &&
            expiry.UtcDateTime.Date < DateTimeOffset.UtcNow.Date)
            throw new ValidationAppException("validation.booking_expiry_invalid");
    }
}
