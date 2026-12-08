using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>متجر وحجز تطبيق العملاء (0279): الكتالوج والعروض والحاسبة والطلبات والإحالة.</summary>
public interface ICustomerAppStoreRepository
{
    Task<IReadOnlyList<CustomerAppCatalogItem>> ListCatalogAsync(bool activeOnly, CancellationToken ct = default);
    Task<CustomerAppCatalogItem?> GetCatalogAsync(Guid id, CancellationToken ct = default);
    Task SaveCatalogAsync(CustomerAppCatalogItem item, Guid userId, CancellationToken ct = default);

    Task<IReadOnlyList<CustomerAppOffer>> ListOffersAsync(DateTimeOffset? liveAt, CancellationToken ct = default);
    Task<CustomerAppOffer?> GetOfferAsync(Guid id, CancellationToken ct = default);
    Task SaveOfferAsync(CustomerAppOffer offer, Guid userId, CancellationToken ct = default);

    Task<IReadOnlyList<CustomerAppLaserArea>> ListAreasAsync(bool activeOnly, CancellationToken ct = default);
    Task SaveAreaAsync(CustomerAppLaserArea area, CancellationToken ct = default);

    Task<IReadOnlyList<CustomerAppBranch>> ListBranchesAsync(CancellationToken ct = default);
    /// <summary>فرع كل سجل عميل (null = سجل على مستوى الشركة).</summary>
    Task<IReadOnlyList<(Guid CustomerId, Guid? BranchId)>> GetCustomerBranchesAsync(
        IReadOnlyList<Guid> customerIds, CancellationToken ct = default);
    Task<IReadOnlyList<CustomerAppWorkWindow>> ListWorkWindowsAsync(Guid branchId,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);

    Task<Guid> CreateRequestAsync(CustomerAppRequest request, CancellationToken ct = default);
    Task<int> CountPendingRequestsAsync(Guid accountId, CancellationToken ct = default);
    Task<IReadOnlyList<CustomerAppRequest>> ListRequestsForAccountAsync(Guid accountId, int take,
        CancellationToken ct = default);
    Task<bool> CancelRequestAsync(Guid accountId, Guid requestId, CancellationToken ct = default);
    Task<IReadOnlyList<CustomerAppRequest>> ListRequestsAsync(string? status, Guid? branchId, int take,
        CancellationToken ct = default);
    Task<bool> HandleRequestAsync(Guid requestId, string status, string? staffNote, Guid userId,
        CancellationToken ct = default);

    Task<decimal> SumPaidSinceAsync(IReadOnlyList<Guid> customerIds, DateOnly since, CancellationToken ct = default);
    Task<string> EnsureReferralCodeAsync(Guid accountId, Func<string> generate, CancellationToken ct = default);
    Task<bool> CreateReferralAsync(Guid accountId, string friendName, string friendPhone,
        CancellationToken ct = default);
    Task<IReadOnlyList<CustomerAppReferral>> ListReferralsAsync(Guid? accountId, int take,
        CancellationToken ct = default);
    Task<bool> HandleReferralAsync(Guid referralId, string status, Guid userId, CancellationToken ct = default);
}

public sealed partial class CustomerAppStoreRepository : ICustomerAppStoreRepository
{
    private readonly IDbConnectionFactory _factory;

    public CustomerAppStoreRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<IReadOnlyList<CustomerAppCatalogItem>> ListCatalogAsync(bool activeOnly,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppCatalogItem>(new CommandDefinition(CatalogSelect + "\n" + """
            WHERE (NOT @activeOnly OR c.is_active)
            ORDER BY c.sort_order, c.title
            """, new { activeOnly }, cancellationToken: ct))).ToList();
    }

    public async Task<CustomerAppCatalogItem?> GetCatalogAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<CustomerAppCatalogItem>(new CommandDefinition(
            CatalogSelect + " WHERE c.id = @id", new { id }, cancellationToken: ct));
    }

    public async Task SaveCatalogAsync(CustomerAppCatalogItem item, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_app_catalog (id, kind, title, description, item_id, quantity, price,
                old_price, validity_days, shareable, is_active, sort_order, created_by, updated_by)
            VALUES (@Id, @Kind, @Title, @Description, @ItemId, @Quantity, @Price, @OldPrice,
                @ValidityDays, @Shareable, @IsActive, @SortOrder, @userId, @userId)
            ON CONFLICT (id) DO UPDATE SET kind = EXCLUDED.kind, title = EXCLUDED.title,
                description = EXCLUDED.description, item_id = EXCLUDED.item_id,
                quantity = EXCLUDED.quantity, price = EXCLUDED.price, old_price = EXCLUDED.old_price,
                validity_days = EXCLUDED.validity_days, shareable = EXCLUDED.shareable,
                is_active = EXCLUDED.is_active, sort_order = EXCLUDED.sort_order,
                updated_at = now(), updated_by = EXCLUDED.updated_by
            """, new
        {
            item.Id, item.Kind, item.Title, item.Description, item.ItemId, item.Quantity, item.Price,
            item.OldPrice, item.ValidityDays, item.Shareable, item.IsActive, item.SortOrder, userId
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<CustomerAppOffer>> ListOffersAsync(DateTimeOffset? liveAt,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppOffer>(new CommandDefinition(OfferSelect + "\n" + """
            WHERE @liveAt::timestamptz IS NULL
               OR (o.is_active AND o.starts_at <= @liveAt AND o.ends_at > @liveAt)
            ORDER BY o.ends_at
            """, new { liveAt = DbTime.Utc(liveAt) }, cancellationToken: ct))).ToList();
    }

    public async Task<CustomerAppOffer?> GetOfferAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<CustomerAppOffer>(new CommandDefinition(
            OfferSelect + " WHERE o.id = @id", new { id }, cancellationToken: ct));
    }

    public async Task SaveOfferAsync(CustomerAppOffer offer, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_app_offers (id, title, body, catalog_id, price, old_price, starts_at,
                ends_at, min_tier, is_active, created_by)
            VALUES (@Id, @Title, @Body, @CatalogId, @Price, @OldPrice, @StartsAt, @EndsAt, @MinTier,
                @IsActive, @userId)
            ON CONFLICT (id) DO UPDATE SET title = EXCLUDED.title, body = EXCLUDED.body,
                catalog_id = EXCLUDED.catalog_id, price = EXCLUDED.price, old_price = EXCLUDED.old_price,
                starts_at = EXCLUDED.starts_at, ends_at = EXCLUDED.ends_at, min_tier = EXCLUDED.min_tier,
                is_active = EXCLUDED.is_active
            """, new
        {
            offer.Id, offer.Title, offer.Body, offer.CatalogId, offer.Price, offer.OldPrice,
            StartsAt = DbTime.Utc(offer.StartsAt), EndsAt = DbTime.Utc(offer.EndsAt), offer.MinTier,
            offer.IsActive, userId
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<CustomerAppLaserArea>> ListAreasAsync(bool activeOnly,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppLaserArea>(new CommandDefinition("""
            SELECT id, name, pulses, sort_order AS SortOrder, is_active AS IsActive
            FROM customer_app_laser_areas
            WHERE (NOT @activeOnly OR is_active)
            ORDER BY sort_order, name
            """, new { activeOnly }, cancellationToken: ct))).ToList();
    }

    public async Task SaveAreaAsync(CustomerAppLaserArea area, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_app_laser_areas (id, name, pulses, sort_order, is_active)
            VALUES (@Id, @Name, @Pulses, @SortOrder, @IsActive)
            ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name, pulses = EXCLUDED.pulses,
                sort_order = EXCLUDED.sort_order, is_active = EXCLUDED.is_active
            """, area, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<CustomerAppBranch>> ListBranchesAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppBranch>(new CommandDefinition("""
            SELECT id, name_ar AS Name FROM branches WHERE is_active ORDER BY name_ar
            """, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<CustomerAppWorkWindow>> ListWorkWindowsAsync(Guid branchId,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        // فترات العمل = شاشة المواعيد (بلا الإجازات)؛ والمشغول = حجوزات بوقت جلسة وموظف مسند.
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppWorkWindow>(new CommandDefinition("""
            SELECT a.employee_id AS EmployeeId, false AS IsBusy,
                   a.starts_at AS StartsAt, a.ends_at AS EndsAt
            FROM appointments a
            WHERE a.branch_id = @branchId AND a.is_active AND NOT a.is_leave
              AND a.status NOT IN ('cancelled', 'no_show')
              AND a.starts_at < @to AND a.ends_at > @from
            UNION ALL
            SELECT b.assigned_employee_id, true, b.starts_at, b.ends_at
            FROM bookings b
            WHERE b.assigned_employee_id IS NOT NULL
              AND b.starts_at IS NOT NULL AND b.ends_at IS NOT NULL
              AND b.status NOT IN ('cancelled', 'expired')
              AND b.starts_at < @to AND b.ends_at > @from
            """, new { branchId, from = DbTime.Utc(from), to = DbTime.Utc(to) }, cancellationToken: ct))).ToList();
    }

    private const string CatalogSelect = """
        SELECT c.id, c.kind, c.title, c.description, c.item_id AS ItemId, i.name_ar AS ItemName,
               c.quantity, c.price, c.old_price AS OldPrice, c.validity_days AS ValidityDays,
               c.shareable, c.is_active AS IsActive, c.sort_order AS SortOrder
        FROM customer_app_catalog c
        LEFT JOIN items i ON i.id = c.item_id
        """;

    private const string OfferSelect = """
        SELECT o.id, o.title, o.body, o.catalog_id AS CatalogId, o.price, o.old_price AS OldPrice,
               o.starts_at AS StartsAt, o.ends_at AS EndsAt, o.min_tier AS MinTier,
               o.is_active AS IsActive
        FROM customer_app_offers o
        """;
}
