using Ubp.Core;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// إدارة متجر وطلبات تطبيق العملاء من جهة الموظفين (0279).
/// الطلبات والإحالات: شاشة «طلبات تطبيق العملاء» (عرض، والتأكيد/الرفض بـ MANAGE_CUSTOMER_APP).
/// الكتالوج والعروض والحاسبة: تعديل الإعدادات العامة (نفس صلاحية إعدادات التطبيق).
/// </summary>
public sealed class CustomerAppStoreAdminService
{
    private const int ListLimit = 200;
    private readonly ICustomerAppStoreRepository _store;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public CustomerAppStoreAdminService(ICustomerAppStoreRepository store, PermissionService permissions,
        AuditService audit)
    {
        _store = store; _permissions = permissions; _audit = audit;
    }

    public async Task<IReadOnlyList<CustomerAppRequest>> ListRequestsAsync(ActorContext actor, string? status,
        Guid? branchId, CancellationToken ct = default)
    {
        await RequireViewAsync(actor, ct);
        return await _store.ListRequestsAsync(status, branchId, ListLimit, ct);
    }

    /// <summary>تأكيد أو رفض طلب معلّق. التأكيد لا يُنشئ حجزًا: الاستقبال يسجّله بالطريقة المعتادة.</summary>
    public async Task HandleRequestAsync(ActorContext actor, Guid requestId, bool confirm, string? note,
        CancellationToken ct = default)
    {
        await RequireManageAsync(actor, ct);
        var status = confirm ? CustomerAppRequestStatuses.Confirmed : CustomerAppRequestStatuses.Rejected;
        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim()[..Math.Min(note.Trim().Length, 500)];
        if (!await _store.HandleRequestAsync(requestId, status, cleanNote, actor.UserId, ct))
            throw new ConflictException("customer_app.request_not_pending");
        await _audit.WriteAsync(actor, "customer_app_requests", requestId.ToString(), status.ToUpperInvariant(),
            null, new { status, note = cleanNote }, ct);
    }

    public async Task<IReadOnlyList<CustomerAppReferral>> ListReferralsAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireViewAsync(actor, ct);
        return await _store.ListReferralsAsync(null, ListLimit, ct);
    }

    public async Task SetReferralStatusAsync(ActorContext actor, Guid referralId, string status,
        CancellationToken ct = default)
    {
        await RequireManageAsync(actor, ct);
        if (status is not ("pending" or "joined" or "rewarded" or "rejected"))
            throw new ValidationAppException("customer_app.status_invalid");
        if (!await _store.HandleReferralAsync(referralId, status, actor.UserId, ct))
            throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "customer_app_referrals", referralId.ToString(), "STATUS",
            null, new { status }, ct);
    }

    public async Task<IReadOnlyList<CustomerAppCatalogItem>> ListCatalogAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SettingsGeneral, ActionCodes.View, ct: ct);
        return await _store.ListCatalogAsync(activeOnly: false, ct);
    }

    public async Task SaveCatalogAsync(ActorContext actor, CustomerAppCatalogItem item,
        CancellationToken ct = default)
    {
        await RequireSettingsEditAsync(actor, ct);
        item.Title = item.Title?.Trim() ?? "";
        if (item.Title.Length is 0 or > 150) throw new ValidationAppException("customer_app.title_required");
        if (!CustomerAppCatalogKinds.IsValid(item.Kind)) throw new ValidationAppException("customer_app.kind_invalid");
        if (item.Price < 0 || item.Quantity <= 0 || item.OldPrice < 0 || item.ValidityDays <= 0)
            throw new ValidationAppException("customer_app.amount_invalid");
        if (item.Id == Guid.Empty) item.Id = Guid.NewGuid();
        await _store.SaveCatalogAsync(item, actor.UserId, ct);
        await _audit.WriteAsync(actor, "customer_app_catalog", item.Id.ToString(), "SAVE", null, item, ct);
    }

    public async Task<IReadOnlyList<CustomerAppOffer>> ListOffersAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SettingsGeneral, ActionCodes.View, ct: ct);
        return await _store.ListOffersAsync(null, ct);
    }

    public async Task SaveOfferAsync(ActorContext actor, CustomerAppOffer offer, CancellationToken ct = default)
    {
        await RequireSettingsEditAsync(actor, ct);
        offer.Title = offer.Title?.Trim() ?? "";
        if (offer.Title.Length is 0 or > 150) throw new ValidationAppException("customer_app.title_required");
        if (offer.EndsAt <= offer.StartsAt) throw new ValidationAppException("customer_app.offer_range_invalid");
        if (offer.Price < 0 || offer.OldPrice < 0) throw new ValidationAppException("customer_app.amount_invalid");
        if (offer.MinTier is not (null or CustomerAppTiers.Silver or CustomerAppTiers.Gold or CustomerAppTiers.Platinum))
            throw new ValidationAppException("customer_app.tier_invalid");
        if (offer.Id == Guid.Empty) offer.Id = Guid.NewGuid();
        await _store.SaveOfferAsync(offer, actor.UserId, ct);
        await _audit.WriteAsync(actor, "customer_app_offers", offer.Id.ToString(), "SAVE", null, offer, ct);
    }

    public async Task<IReadOnlyList<CustomerAppLaserArea>> ListAreasAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SettingsGeneral, ActionCodes.View, ct: ct);
        return await _store.ListAreasAsync(activeOnly: false, ct);
    }

    public async Task SaveAreaAsync(ActorContext actor, CustomerAppLaserArea area, CancellationToken ct = default)
    {
        await RequireSettingsEditAsync(actor, ct);
        area.Name = area.Name?.Trim() ?? "";
        if (area.Name.Length is 0 or > 100) throw new ValidationAppException("customer_app.title_required");
        if (area.Pulses <= 0) throw new ValidationAppException("customer_app.amount_invalid");
        if (area.Id == Guid.Empty) area.Id = Guid.NewGuid();
        await _store.SaveAreaAsync(area, ct);
        await _audit.WriteAsync(actor, "customer_app_laser_areas", area.Id.ToString(), "SAVE", null, area, ct);
    }

    private Task RequireViewAsync(ActorContext actor, CancellationToken ct) =>
        _permissions.RequireAsync(actor, ScreenCodes.CustomerAppRequests, ActionCodes.View, ct: ct);

    private Task RequireManageAsync(ActorContext actor, CancellationToken ct) =>
        _permissions.RequireAsync(actor, ScreenCodes.CustomerAppRequests, ActionCodes.ManageCustomerApp, ct: ct);

    private Task RequireSettingsEditAsync(ActorContext actor, CancellationToken ct) =>
        _permissions.RequireAsync(actor, ScreenCodes.SettingsGeneral, ActionCodes.Edit, ct: ct);
}
