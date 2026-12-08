using System.Security.Cryptography;
using Ubp.Core;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// المتجر والحجز في تطبيق العملاء (0279) من جهة العميل. لا يُنشئ حجزًا ولا قيدًا ولا يحصّل فلوس:
/// كل ما يفعله العميل «طلب» يراجعه الاستقبال، والدفع في الفرع.
/// </summary>
public sealed class CustomerAppStoreService
{
    public const int MaxPendingRequests = 5;
    public const int HistoryLimit = 50;
    private static readonly TimeSpan MinLeadTime = TimeSpan.FromHours(2);
    private static readonly TimeZoneInfo Cairo = ResolveCairo();

    private readonly ICustomerAppStoreRepository _store;
    private readonly CustomerAppAdminService _admin;
    private readonly TimeProvider _clock;

    public CustomerAppStoreService(ICustomerAppStoreRepository store, CustomerAppAdminService admin,
        TimeProvider? clock = null)
    {
        _store = store; _admin = admin; _clock = clock ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<CustomerAppBranch>> ListBranchesAsync(CustomerAppIdentity identity,
        CancellationToken ct = default)
    {
        Require((await ReadyAsync(identity, ct)).ShowBooking);
        return await _store.ListBranchesAsync(ct);
    }

    /// <summary>
    /// الخانات المتاحة في يوم: خانة متاحة لو فيه موظف له فترة عمل تغطيها بالكامل ومفيش عليه
    /// موعد عميل في نفس الوقت. الاستقبال هو اللي يأكد ويختار الموظف.
    /// </summary>
    public async Task<IReadOnlyList<DateTimeOffset>> ListSlotsAsync(CustomerAppIdentity identity,
        Guid branchId, DateOnly day, CancellationToken ct = default)
    {
        var settings = await ReadyAsync(identity, ct);
        Require(settings.ShowBooking);
        var now = _clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Cairo).DateTime);
        if (day < today || day > today.AddDays(Math.Clamp(settings.BookingDaysAhead, 1, 60)))
            return Array.Empty<DateTimeOffset>();

        var dayStart = LocalMidnight(day);
        var windows = await _store.ListWorkWindowsAsync(branchId, dayStart, dayStart.AddDays(1), ct);
        var step = TimeSpan.FromMinutes(Math.Clamp(settings.SlotMinutes, 15, 120));
        var slots = new List<DateTimeOffset>();
        for (var start = dayStart; start < dayStart.AddDays(1); start += step)
        {
            var end = start + step;
            if (start < now + MinLeadTime) continue;
            var free = windows.Where(w => !w.IsBusy && w.StartsAt <= start && w.EndsAt >= end)
                .Select(w => w.EmployeeId).Distinct()
                .Any(emp => !windows.Any(b => b.IsBusy && b.EmployeeId == emp &&
                                              b.StartsAt < end && b.EndsAt > start));
            if (free) slots.Add(start);
        }
        return slots;
    }

    public async Task<Guid> RequestBookingAsync(CustomerAppIdentity identity, Guid branchId,
        DateTimeOffset start, string? service, string? notes, CancellationToken ct = default)
    {
        var slots = await ListSlotsAsync(identity, branchId,
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, Cairo).DateTime), ct);
        if (!slots.Contains(start)) throw new ValidationAppException("customer_app.slot_unavailable");
        return await CreateAsync(identity, new CustomerAppRequest
        {
            Kind = CustomerAppRequestKinds.Booking, BranchId = branchId, RequestedStart = start,
            ServiceText = Clip(service, 200), Notes = Clip(notes, 500)
        }, ct);
    }

    public async Task<Guid> RequestPurchaseAsync(CustomerAppIdentity identity, Guid branchId,
        Guid? catalogId, Guid? offerId, string? notes, CancellationToken ct = default)
    {
        var settings = await ReadyAsync(identity, ct);
        Require(settings.ShowShop || settings.ShowOffers);
        if (catalogId is null && offerId is null) throw new ValidationAppException("customer_app.item_required");
        if (catalogId is { } cid && (await _store.GetCatalogAsync(cid, ct)) is not { IsActive: true })
            throw new ValidationAppException("customer_app.item_unavailable");
        if (offerId is { } oid)
        {
            var offer = await _store.GetOfferAsync(oid, ct);
            var now = _clock.GetUtcNow();
            if (offer is null || !offer.IsActive || offer.StartsAt > now || offer.EndsAt <= now)
                throw new ValidationAppException("customer_app.offer_expired");
            var tier = await GetMembershipCoreAsync(identity, settings, ct);
            if (CustomerAppTiers.Rank(tier.Tier) < CustomerAppTiers.Rank(offer.MinTier))
                throw new ValidationAppException("customer_app.offer_tier");
        }
        if (!(await _store.ListBranchesAsync(ct)).Any(b => b.Id == branchId))
            throw new ValidationAppException("customer_app.branch_invalid");
        return await CreateAsync(identity, new CustomerAppRequest
        {
            Kind = CustomerAppRequestKinds.Purchase, BranchId = branchId, CatalogId = catalogId,
            OfferId = offerId, Notes = Clip(notes, 500)
        }, ct);
    }

    public async Task<IReadOnlyList<CustomerAppRequest>> ListMyRequestsAsync(CustomerAppIdentity identity,
        CancellationToken ct = default)
    {
        await ReadyAsync(identity, ct);
        return await _store.ListRequestsForAccountAsync(identity.AccountId, HistoryLimit, ct);
    }

    public async Task CancelMyRequestAsync(CustomerAppIdentity identity, Guid requestId,
        CancellationToken ct = default)
    {
        await ReadyAsync(identity, ct);
        if (!await _store.CancelRequestAsync(identity.AccountId, requestId, ct))
            throw new ValidationAppException("customer_app.request_not_pending");
    }

    public async Task<IReadOnlyList<CustomerAppCatalogItem>> ListCatalogAsync(CustomerAppIdentity identity,
        CancellationToken ct = default)
    {
        Require((await ReadyAsync(identity, ct)).ShowShop);
        return await _store.ListCatalogAsync(activeOnly: true, ct);
    }

    /// <summary>العروض السارية الآن؛ عرض لمستوى أعلى من مستوى العميل يظهر مقفولًا للتشويق.</summary>
    public async Task<(IReadOnlyList<CustomerAppOffer> Offers, string Tier)> ListOffersAsync(
        CustomerAppIdentity identity, CancellationToken ct = default)
    {
        var settings = await ReadyAsync(identity, ct);
        Require(settings.ShowOffers);
        var tier = await GetMembershipCoreAsync(identity, settings, ct);
        return (await _store.ListOffersAsync(_clock.GetUtcNow(), ct), tier.Tier);
    }

    public async Task<(decimal PulsePrice, IReadOnlyList<CustomerAppLaserArea> Areas)> GetCalculatorAsync(
        CustomerAppIdentity identity, CancellationToken ct = default)
    {
        var settings = await ReadyAsync(identity, ct);
        Require(settings.ShowCalculator);
        return (settings.PulsePrice, await _store.ListAreasAsync(activeOnly: true, ct));
    }

    public async Task<CustomerAppMembership> GetMembershipAsync(CustomerAppIdentity identity,
        CancellationToken ct = default)
    {
        var settings = await ReadyAsync(identity, ct);
        var membership = await GetMembershipCoreAsync(identity, settings, ct);
        if (settings.ShowReferral)
        {
            membership.ReferralCode = await _store.EnsureReferralCodeAsync(identity.AccountId, NewCode, ct);
            membership.ReferralRewardText = settings.ReferralRewardText;
        }
        return membership;
    }

    public async Task ReferFriendAsync(CustomerAppIdentity identity, string? name, string? phone,
        CancellationToken ct = default)
    {
        Require((await ReadyAsync(identity, ct)).ShowReferral);
        var cleanName = Clip(name, 100);
        var normalized = CustomerAppPhone.Normalize(phone);
        if (string.IsNullOrWhiteSpace(cleanName)) throw new ValidationAppException("customer_app.friend_name_required");
        if (normalized is null) throw new ValidationAppException("customer_app.phone_invalid");
        if (normalized == identity.Phone) throw new ValidationAppException("customer_app.refer_self");
        if (!await _store.CreateReferralAsync(identity.AccountId, cleanName, normalized, ct))
            throw new ValidationAppException("customer_app.friend_exists");
    }

    private async Task<CustomerAppMembership> GetMembershipCoreAsync(CustomerAppIdentity identity,
        CustomerAppSettings settings, CancellationToken ct)
    {
        var since = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime).AddYears(-1);
        var paid = await _store.SumPaidSinceAsync(identity.CustomerIds, since, ct);
        return CustomerAppTiers.Resolve(paid, settings);
    }

    private async Task<Guid> CreateAsync(CustomerAppIdentity identity, CustomerAppRequest request,
        CancellationToken ct)
    {
        if (await _store.CountPendingRequestsAsync(identity.AccountId, ct) >= MaxPendingRequests)
            throw new ValidationAppException("customer_app.too_many_requests");
        var records = await _store.GetCustomerBranchesAsync(identity.CustomerIds, ct);
        if (records.Count == 0) throw new ForbiddenException("customer_app.unauthorized");
        // سجل العميل في نفس الفرع إن وُجد، وإلا أول سجل له.
        var sameBranch = records.FirstOrDefault(r => r.BranchId == request.BranchId);
        request.CustomerId = sameBranch.CustomerId != Guid.Empty ? sameBranch.CustomerId : records[0].CustomerId;
        request.AccountId = identity.AccountId;
        return await _store.CreateRequestAsync(request, ct);
    }

    private async Task<CustomerAppSettings> ReadyAsync(CustomerAppIdentity identity, CancellationToken ct)
    {
        if (identity.MustChangePassword) throw new ForbiddenException("customer_app.must_change_password");
        return await _admin.GetSettingsCoreAsync(ct);
    }

    private static void Require(bool enabled)
    {
        if (!enabled) throw new ForbiddenException("customer_app.section_disabled");
    }

    private static string? Clip(string? value, int max)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private static string NewCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<char> chars = stackalloc char[7];
        for (var i = 0; i < chars.Length; i++) chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    private static DateTimeOffset LocalMidnight(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, Cairo.GetUtcOffset(local));
    }

    private static TimeZoneInfo ResolveCairo()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
    }
}
