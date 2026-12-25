namespace Ubp.Core.Models;

/// <summary>حالات متابعة عميل فيس بوك — ثلاث فقط، و«تم التكويد» لا تُختار يدويًا.</summary>
public static class FacebookCustomerStatuses
{
    public const string Interested = "interested";
    public const string Closed = "closed";
    public const string Converted = "converted";

    public static bool IsManual(string? status) =>
        status is Interested or Closed;

    public static bool IsValid(string? status) =>
        status is Interested or Closed or Converted;
}

/// <summary>
/// عميل قادم من فيس بوك: تسجيل ومتابعة فقط، منفصل تمامًا عن العملاء العاديين.
/// سطر واحد لكل رقم تليفون، ولا يظهر في أي شاشة أخرى إلا بعد التكويد
/// كعميل عادي وربطه به هنا.
/// </summary>
public sealed class FacebookCustomer
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Phone { get; set; } = "";
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public string? InterestedService { get; set; }
    public string Status { get; set; } = FacebookCustomerStatuses.Interested;
    public string? Notes { get; set; }
    public DateTime RegisteredAt { get; set; }
    public Guid? CustomerId { get; set; }
    public string? CustomerCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; } = 1;
    public bool IsConverted => CustomerId is not null;
}

public sealed class FacebookCustomerInput
{
    public string Name { get; set; } = "";
    public string Phone { get; set; } = "";
    public Guid BranchId { get; set; }
    public string? InterestedService { get; set; }
    public string Status { get; set; } = FacebookCustomerStatuses.Interested;
    public string? Notes { get; set; }
}

public sealed class FacebookCustomerFilter
{
    public string? Phone { get; set; }
    public string? Name { get; set; }
    public List<Guid> BranchIds { get; set; } = new();
    public List<string> Statuses { get; set; } = new();
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
}

/// <summary>سجل تاريخي لتحديث حقل واحد (حالة/خدمة/ملاحظات/…) بقيمته وتاريخه ومستخدمه.</summary>
public sealed class FacebookCustomerHistoryEntry
{
    public Guid Id { get; set; }
    public Guid FacebookCustomerId { get; set; }
    public string FieldName { get; set; } = "";
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedByName { get; set; }
}

/// <summary>خدمة اشتراها العميل المكود: التاريخ والمستخدم والمتبقي.</summary>
public sealed class FacebookCustomerBookingRow
{
    public DateTime BookingDate { get; set; }
    public string? BookingNo { get; set; }
    public string ServiceName { get; set; } = "";
    public string? CreatedByName { get; set; }
    public decimal Quantity { get; set; }
    public decimal RemainingQty { get; set; }
}

/// <summary>مبلغ مسدد من العميل المكود: التاريخ والقيمة.</summary>
public sealed class FacebookCustomerPaymentRow
{
    public DateTime PaidDate { get; set; }
    public string? DocNo { get; set; }
    public string Kind { get; set; } = "";
    public decimal Amount { get; set; }
}
