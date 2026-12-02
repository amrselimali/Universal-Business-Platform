using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// تصحيح سعر بند خدمة محجوزة من شاشة «الحجوزات/الاحتياطيات» — يعمل حتى بعد اعتماد المراجعة
/// ويُرحّل قيد تسوية مستقلًا بالفرق — 0237.
/// </summary>
public sealed partial class BookingService
{
    public async Task<BookingPriceAdjustment> AdjustLinePriceAsync(ActorContext actor,
        BookingPriceAdjustmentInput input, CancellationToken ct = default)
    {
        // صلاحية مستقلة: تُمنح على شاشة الاحتياطيات أو شاشة الحجوزات.
        if (!await _permissions.HasAsync(actor, ScreenCodes.Reservations,
                ActionCodes.AdjustPrice, ct) &&
            !await _permissions.HasAsync(actor, ScreenCodes.SalesBookings,
                ActionCodes.AdjustPrice, ct))
            throw new ForbiddenException();

        var adjustment = await _bookings.AdjustLinePriceAsync(input, actor.UserId, ct);
        BranchScope.Ensure(actor, adjustment.BranchId);
        await _audit.WriteAsync(actor, "booking_price_adjustments", adjustment.Id.ToString(),
            "INSERT", null, new
            {
                adjustment.DocNo, adjustment.BookingId, adjustment.LineId,
                adjustment.OldUnitPrice, adjustment.NewUnitPrice, adjustment.DiffAmount,
                adjustment.Reason
            }, ct);
        return adjustment;
    }
}
