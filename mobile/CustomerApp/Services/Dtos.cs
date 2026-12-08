namespace CustomerApp.Services;

public sealed class AppConfigDto
{
    public bool Enabled { get; set; }
    public string AppName { get; set; } = "";
    public string PrimaryColor { get; set; } = "#E91E8C";
    public ScreensDto Screens { get; set; } = new();
}

public sealed class ScreensDto
{
    public bool Packages { get; set; } = true;
    public bool Sessions { get; set; } = true;
    public bool Payments { get; set; } = true;
    public bool Appointments { get; set; } = true;
    public bool Balance { get; set; } = true;
    public bool Booking { get; set; } = true;
    public bool Shop { get; set; } = true;
    public bool Offers { get; set; } = true;
    public bool Calculator { get; set; } = true;
    public bool Referral { get; set; } = true;
}

public sealed class LoginDto
{
    public string Token { get; set; } = "";
    public bool MustChangePassword { get; set; }
    public string? Name { get; set; }
}

public sealed class HomeDto
{
    public string Name { get; set; } = "";
    public decimal RemainingSessions { get; set; }
    public int ActivePackages { get; set; }
    public decimal? DueAmount { get; set; }
    public AppointmentDto? NextAppointment { get; set; }
    public int ExpiringSoon { get; set; }
}

public sealed class PackageDto
{
    public string? BranchName { get; set; }
    public string? BookingNo { get; set; }
    public DateTime BookingDate { get; set; }
    public string ItemName { get; set; } = "";
    public decimal BookedQty { get; set; }
    public decimal ConsumedQty { get; set; }
    public decimal RemainingQty { get; set; }
    public decimal? UnitPrice { get; set; }
    public decimal? PackageValue { get; set; }
    public decimal? PaidAmount { get; set; }
    public decimal? DueAmount { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed class SessionDto
{
    public DateTime Date { get; set; }
    public string ItemName { get; set; } = "";
    public decimal Quantity { get; set; }
    public string? BranchName { get; set; }
    public string? EmployeeName { get; set; }
}

public sealed class PaymentDto
{
    public DateTime Date { get; set; }
    public string? DocNo { get; set; }
    public decimal Amount { get; set; }
    public string? BranchName { get; set; }
}

public sealed class AppointmentDto
{
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string Status { get; set; } = "";
    public string? BranchName { get; set; }
    public string? EmployeeName { get; set; }
}

public sealed class BranchDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public sealed class CatalogDto
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "package";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public decimal Quantity { get; set; }
    public decimal Price { get; set; }
    public decimal? OldPrice { get; set; }
    public int? ValidityDays { get; set; }
    public bool Shareable { get; set; }
}

public sealed class OfferDto
{
    public Guid Id { get; set; }
    public string Title { get; set; } = "";
    public string? Body { get; set; }
    public Guid? CatalogId { get; set; }
    public decimal? Price { get; set; }
    public decimal? OldPrice { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string? MinTier { get; set; }
    public bool Locked { get; set; }
}

public sealed class CalculatorDto
{
    public decimal PulsePrice { get; set; }
    public List<AreaDto> Areas { get; set; } = new();
}

public sealed class AreaDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int Pulses { get; set; }
}

public sealed class MembershipDto
{
    public string Tier { get; set; } = "member";
    public decimal PaidLast12Months { get; set; }
    public string? NextTier { get; set; }
    public decimal? RemainingToNext { get; set; }
    public string? ReferralCode { get; set; }
    public string? ReferralRewardText { get; set; }
}

public sealed class RequestDto
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "";
    public string? BranchName { get; set; }
    public string? Title { get; set; }
    public DateTimeOffset? RequestedStart { get; set; }
    public string Status { get; set; } = "";
    public string? StaffNote { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class IdDto
{
    public Guid Id { get; set; }
}
