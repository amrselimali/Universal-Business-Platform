using Ubp.Application.Services;
using Ubp.Core.Models;

namespace Ubp.Web.Endpoints;

/// <summary>
/// المتجر والحجز في تطبيق العملاء (0279) — تحت نفس مجموعة الجلسة المؤمّنة (X-Customer-Token).
/// كل الطلبات تُسجَّل باسم الحساب من الجلسة، لا بأي معرّف عميل يرسله التطبيق.
/// </summary>
public static class CustomerAppStoreEndpoints
{
    public sealed record BookingRequest(Guid BranchId, DateTimeOffset Start, string? Service, string? Notes);
    public sealed record PurchaseRequest(Guid BranchId, Guid? CatalogId, Guid? OfferId, string? Notes);
    public sealed record ReferRequest(string? Name, string? Phone);

    public static RouteGroupBuilder MapCustomerAppStoreEndpoints(this RouteGroupBuilder secured)
    {
        secured.MapGet("/branches", (HttpContext c, CustomerAppStoreService s, CancellationToken ct) =>
            s.ListBranchesAsync(Id(c), ct));
        secured.MapGet("/slots", async (HttpContext c, Guid branchId, DateOnly day,
            CustomerAppStoreService s, CancellationToken ct) =>
            Results.Ok(await s.ListSlotsAsync(Id(c), branchId, day, ct)));
        secured.MapPost("/requests/booking", async (HttpContext c, BookingRequest r,
            CustomerAppStoreService s, CancellationToken ct) =>
            Results.Ok(new { id = await s.RequestBookingAsync(Id(c), r.BranchId, r.Start, r.Service, r.Notes, ct) }));
        secured.MapPost("/requests/purchase", async (HttpContext c, PurchaseRequest r,
            CustomerAppStoreService s, CancellationToken ct) =>
            Results.Ok(new { id = await s.RequestPurchaseAsync(Id(c), r.BranchId, r.CatalogId, r.OfferId, r.Notes, ct) }));
        secured.MapGet("/requests", async (HttpContext c, CustomerAppStoreService s, CancellationToken ct) =>
            Results.Ok((await s.ListMyRequestsAsync(Id(c), ct)).Select(Shape)));
        secured.MapPost("/requests/{id:guid}/cancel", async (HttpContext c, Guid id,
            CustomerAppStoreService s, CancellationToken ct) =>
        {
            await s.CancelMyRequestAsync(Id(c), id, ct);
            return Results.Ok(new { success = true });
        });
        secured.MapGet("/catalog", async (HttpContext c, CustomerAppStoreService s, CancellationToken ct) =>
            Results.Ok((await s.ListCatalogAsync(Id(c), ct)).Select(x => new
            {
                x.Id, x.Kind, x.Title, x.Description, x.Quantity, x.Price, x.OldPrice, x.ValidityDays, x.Shareable
            })));
        secured.MapGet("/offers", async (HttpContext c, CustomerAppStoreService s, CancellationToken ct) =>
        {
            var (offers, tier) = await s.ListOffersAsync(Id(c), ct);
            return Results.Ok(offers.Select(o => new
            {
                o.Id, o.Title, o.Body, o.CatalogId, o.Price, o.OldPrice, o.EndsAt, o.MinTier,
                locked = CustomerAppTiers.Rank(tier) < CustomerAppTiers.Rank(o.MinTier)
            }));
        });
        secured.MapGet("/calculator", async (HttpContext c, CustomerAppStoreService s, CancellationToken ct) =>
        {
            var (price, areas) = await s.GetCalculatorAsync(Id(c), ct);
            return Results.Ok(new { pulsePrice = price, areas = areas.Select(a => new { a.Id, a.Name, a.Pulses }) });
        });
        secured.MapGet("/membership", (HttpContext c, CustomerAppStoreService s, CancellationToken ct) =>
            s.GetMembershipAsync(Id(c), ct));
        secured.MapPost("/referrals", async (HttpContext c, ReferRequest r, CustomerAppStoreService s,
            CancellationToken ct) =>
        {
            await s.ReferFriendAsync(Id(c), r.Name, r.Phone, ct);
            return Results.Ok(new { success = true });
        });
        return secured;
    }

    private static CustomerAppIdentity Id(HttpContext c) => CustomerAppEndpoints.Identity(c);

    private static object Shape(CustomerAppRequest r) => new
    {
        r.Id, r.Kind, r.BranchName, title = r.OfferTitle ?? r.CatalogTitle ?? r.ServiceText,
        r.RequestedStart, r.Status, r.StaffNote, r.CreatedAt
    };
}
