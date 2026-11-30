namespace StaffApp.Services;

public sealed class LoginResponse
{
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public bool MustChangePassword { get; set; }
}

public sealed class ProfileDto
{
    public string Name { get; set; } = "";
    public string Username { get; set; } = "";
    public List<OptionDto> Branches { get; set; } = new();
    public List<ScreenDto> Screens { get; set; } = new();
}

public sealed class ScreenDto
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public List<string> Actions { get; set; } = new();
}

public sealed class OptionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public sealed class ColumnDto
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class ReservationItemDto
{
    public Guid BookingLineId { get; set; }
    public Guid BranchId { get; set; }
    public decimal RemainingQty { get; set; }
    public Dictionary<string, string?> Values { get; set; } = new();
}

public sealed class ReservationPageDto
{
    public List<ColumnDto> Columns { get; set; } = new();
    public List<ReservationItemDto> Items { get; set; } = new();
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
}

public sealed class ExecutionFormDto
{
    public Guid BookingLineId { get; set; }
    public string CustomerName { get; set; } = "";
    public string ItemName { get; set; } = "";
    public decimal RemainingQty { get; set; }
    public bool EmployeeRequired { get; set; }
    public Guid? DefaultEmployeeId { get; set; }
    public bool MeterRequired { get; set; }
    public string UnitsLabel { get; set; } = "";
    public List<OptionDto> Employees { get; set; } = new();
    public List<OptionDto> MeterAssets { get; set; } = new();
}
