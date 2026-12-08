namespace Ubp.Core.Models;

/// <summary>صنف في كتالوج التطبيق: باقة أو كارت مدفوع مقدمًا (0279).</summary>
public sealed class CustomerAppCatalogItem
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = CustomerAppCatalogKinds.Package;
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public Guid? ItemId { get; set; }
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; } = 1;
    public decimal Price { get; set; }
    public decimal? OldPrice { get; set; }
    public int? ValidityDays { get; set; }
    public bool Shareable { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}

public static class CustomerAppCatalogKinds
{
    public const string Package = "package";
    public const string Card = "card";
    public static bool IsValid(string? kind) => kind is Package or Card;
}

/// <summary>عرض بفترة سريان ومستوى عضوية أدنى اختياري.</summary>
public sealed class CustomerAppOffer
{
    public Guid Id { get; set; }
    public string Title { get; set; } = "";
    public string? Body { get; set; }
    public Guid? CatalogId { get; set; }
    public decimal? Price { get; set; }
    public decimal? OldPrice { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string? MinTier { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class CustomerAppLaserArea
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int Pulses { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public static class CustomerAppRequestKinds
{
    public const string Booking = "booking";
    public const string Purchase = "purchase";
}

public static class CustomerAppRequestStatuses
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Rejected = "rejected";
    public const string Cancelled = "cancelled";
}

/// <summary>طلب من العميل (حجز أو شراء) — يراجعه الاستقبال.</summary>
public sealed class CustomerAppRequest
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = CustomerAppRequestKinds.Booking;
    public Guid AccountId { get; set; }
    public Guid CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public string? Phone { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public Guid? CatalogId { get; set; }
    public string? CatalogTitle { get; set; }
    public Guid? OfferId { get; set; }
    public string? OfferTitle { get; set; }
    public string? ServiceText { get; set; }
    public DateTimeOffset? RequestedStart { get; set; }
    public string? Notes { get; set; }
    public string Status { get; set; } = CustomerAppRequestStatuses.Pending;
    public string? StaffNote { get; set; }
    public DateTimeOffset? HandledAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class CustomerAppReferral
{
    public Guid Id { get; set; }
    public Guid AccountId { get; set; }
    public string? ReferrerPhone { get; set; }
    public string FriendName { get; set; } = "";
    public string FriendPhone { get; set; } = "";
    public string Status { get; set; } = "pending";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>فرع متاح للحجز في التطبيق.</summary>
public sealed class CustomerAppBranch
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>فترة عمل موظف في الفرع (من شاشة المواعيد) — لحساب الخانات المتاحة.</summary>
public sealed class CustomerAppWorkWindow
{
    public Guid EmployeeId { get; set; }
    /// <summary>true = موعد عميل/حجز يشغل الموظف؛ false = فترة عمل متاحة.</summary>
    public bool IsBusy { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
}

/// <summary>مستوى العضوية والتقدم للمستوى التالي.</summary>
public sealed class CustomerAppMembership
{
    public string Tier { get; set; } = "member";
    public decimal PaidLast12Months { get; set; }
    public string? NextTier { get; set; }
    public decimal? RemainingToNext { get; set; }
    public string? ReferralCode { get; set; }
    public string? ReferralRewardText { get; set; }
}

public static class CustomerAppTiers
{
    public const string Member = "member";
    public const string Silver = "silver";
    public const string Gold = "gold";
    public const string Platinum = "platinum";

    public static int Rank(string? tier) => tier switch
    {
        Silver => 1, Gold => 2, Platinum => 3, _ => 0
    };

    /// <summary>المستوى من إجمالي المدفوع، والمستوى التالي والمبلغ الباقي له.</summary>
    public static CustomerAppMembership Resolve(decimal paid, CustomerAppSettings s)
    {
        var steps = new (string Tier, decimal From)[]
        {
            (Silver, s.SilverFrom), (Gold, s.GoldFrom), (Platinum, s.PlatinumFrom)
        };
        var tier = Member;
        foreach (var step in steps) if (paid >= step.From) tier = step.Tier;
        var next = steps.FirstOrDefault(x => paid < x.From);
        return new CustomerAppMembership
        {
            Tier = tier, PaidLast12Months = paid,
            NextTier = next.Tier, RemainingToNext = next.Tier is null ? null : next.From - paid
        };
    }
}
