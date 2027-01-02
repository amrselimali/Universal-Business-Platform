namespace Ubp.Core.Models;

public static class BookingStatuses
{
    public const string Draft = "draft";
    public const string Confirmed = "confirmed";
    public const string PartiallyDelivered = "partially_delivered";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";

    /// <summary>قابل للتعديل قبل بدء التنفيذ فقط.</summary>
    public static bool IsEditable(string? status) => status is Draft or Confirmed;
}

public static class BookingSources
{
    public const string Manual = "manual";
    /// <summary>حجز موعد فقط: يظهر في شاشة حجز موعد ولا يدخل رصيد الخدمات للتنفيذ.</summary>
    public const string Appointment = "appointment";
    /// <summary>حجز خدمة ناتج من تسوية حساب عميل بشراء خدمة أخرى.</summary>
    public const string Settlement = "settlement";
    public const string Pos = "pos";

    /// <summary>
    /// رصيد افتتاحي لخدمات العميل: التزام/حجز خدمة وليس موعدًا. يُنشأ من شاشة
    /// تكويد العميل أو تعديل أرصدته، ويُستبعد من شاشات المواعيد وطبعها — 0104.
    /// </summary>
    public const string OpeningBalance = "opening";
}

public static class AppointmentStatuses
{
    public const string Scheduled = "scheduled";
    public const string Confirmed = "confirmed";
    public const string InProgress = "in_progress";
    public const string Done = "done";
    public const string Cancelled = "cancelled";
    public const string NoShow = "no_show";

    public static bool IsValid(string? value) =>
        value is Scheduled or Confirmed or InProgress or Done or Cancelled or NoShow;
}

public sealed class Booking
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public string? DocNo { get; set; }
    public DateTime BookingDate { get; set; }
    public string Status { get; set; } = BookingStatuses.Draft;
    public Guid CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public string? CustomerPhone { get; set; }
    public string? CustomerWhatsAppPhone { get; set; }

    /// <summary>أسماء الخدمات/الأصناف المحجوزة مجمّعة لعرضها في عمود «الخدمة المحجوزة».</summary>
    public string? ItemsSummary { get; set; }

    public string Source { get; set; } = BookingSources.Manual;
    public DateTime? DueDate { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    /// <summary>وقت انتهاء صلاحية العرض/الحجز (اختياري؛ NULL = بلا انتهاء).</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
    public Guid? AssignedEmployeeId { get; set; }
    public bool IsSelfie { get; set; }
    public string? EmployeeName { get; set; }
    public Guid? RelatedBookingId { get; set; }
    public Guid? CreatedBy { get; set; }
    public string? CreatedByName { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal DepositAmount { get; set; }
    public string? Notes { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public List<BookingLine> Lines { get; set; } = new();
    public List<BookingAssignment> Assignments { get; set; } = new();

    public bool IsDraft => Status == BookingStatuses.Draft;
    public bool IsConfirmed => Status == BookingStatuses.Confirmed;
    public bool IsClosed => Status is BookingStatuses.Completed or BookingStatuses.Cancelled;
    public decimal DeliveredRatio => TotalAmount == 0 ? 0 : DeliveredAmount / TotalAmount;
    public decimal DeliveredAmount => Lines.Sum(l => l.TotalAmount == 0 ? 0 :
        Math.Round(l.TotalAmount * (l.DeliveredQty / l.Quantity), 2, MidpointRounding.AwayFromZero));
}

public sealed class BookingLine
{
    public Guid Id { get; set; }
    public int LineNo { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemName { get; set; }
    public Guid UnitId { get; set; }
    public string? UnitName { get; set; }
    public Guid WarehouseId { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal DiscountPercent { get; set; }
    public Guid? TaxId { get; set; }
    public decimal TaxRate { get; set; }
    public decimal NetAmount { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal DeliveredQty { get; set; }
    public decimal InvoicedQty { get; set; }
    public decimal CancelledQty { get; set; }
    public decimal ReservedQty { get; set; }
    /// <summary>normal / gift / treatment — 0084.</summary>
    public string OperationType { get; set; } = ServiceOperationTypes.Normal;
    /// <summary>الموظف المسؤول عن الجلسة العلاجية — 0084.</summary>
    public Guid? EmployeeId { get; set; }

    public decimal RemainingQty => Math.Round(Quantity - DeliveredQty - CancelledQty, 4,
        MidpointRounding.AwayFromZero);
}

public sealed class BookingAssignment
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    public string Role { get; set; } = "owner";
    public DateTimeOffset AssignedAt { get; set; }
    public DateTimeOffset? UnassignedAt { get; set; }
}

public sealed class BookingFilter
{
    public Guid? BranchId { get; set; }
    /// <summary>نطاق فروع المستخدم (يُملأ من الخدمة عندما لا يُحدد فرع) — ربط الشاشات باليوزر.</summary>
    public IReadOnlyCollection<Guid> BranchIds { get; set; } = Array.Empty<Guid>();
    public DateTime? Date { get; set; }
    /// <summary>تاريخ البداية (شامل) لفلتر «من تاريخ».</summary>
    public DateTime? From { get; set; }
    /// <summary>تاريخ النهاية (شامل) لفلتر «إلى تاريخ».</summary>
    public DateTime? To { get; set; }
    public string? Status { get; set; }
    /// <summary>أكثر من حالة معاً (مسودة/مؤكد/ملغى).</summary>
    public List<string> Statuses { get; set; } = new();
    public Guid? CustomerId { get; set; }
    /// <summary>بحث باسم العميل أو كوده أو رقم هاتفه أو رقم الحجز.</summary>
    public string? Search { get; set; }

    /// <summary>مصدر الحجز: appointment للمواعيد، وmanual/pos/opening/transfer/settlement لحجوزات الخدمات.</summary>
    public string? Source { get; set; }

    /// <summary>
    /// شاشة حجز موعد فقط: مصدر appointment، ومعه المواعيد القديمة manual ذات وقت
    /// بداية قبل فصل المصدر. حجوزات الخدمات لا تظهر هنا حتى لو مصدرها manual.
    /// </summary>
    public bool AppointmentOnly { get; set; }

    /// <summary>
    /// استبعاد حجوزات الأرصدة الافتتاحية: هي حجوزات خدمات (تُدار من شاشة العملاء
    /// والخدمات المحجوزة) وليست مواعيد عملاء، فلا تظهر في شاشة «حجز موعد» — 0104.
    /// </summary>
    public bool ExcludeOpeningBalances { get; set; }
    /// <summary>الأحدث أولًا (حركات العميل)؛ الافتراضي ترتيب شاشة حجز موعد القائم.</summary>
    public bool NewestFirst { get; set; }
}

public sealed class BookingInput
{
    public Guid BranchId { get; set; }
    public DateTime BookingDate { get; set; } = DateTime.Today;
    public Guid CustomerId { get; set; }
    public DateTime? DueDate { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public Guid? AssignedEmployeeId { get; set; }
    public bool IsSelfie { get; set; }
    public Guid? RelatedBookingId { get; set; }
    public string? Notes { get; set; }
    public List<BookingLineInput> Lines { get; set; } = new();
}

public sealed class BookingLineInput
{
    public Guid ItemId { get; set; }
    public Guid UnitId { get; set; }
    public Guid WarehouseId { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal DiscountPercent { get; set; }
    public Guid? TaxId { get; set; }
    /// <summary>normal / gift / treatment — 0084.</summary>
    public string OperationType { get; set; } = ServiceOperationTypes.Normal;
    /// <summary>الموظف المسؤول عن الجلسة العلاجية — 0084.</summary>
    public Guid? EmployeeId { get; set; }
}

public sealed class Appointment
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public Guid EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    public Guid? BookingId { get; set; }
    public string? BookingNo { get; set; }
    public Guid? CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string Status { get; set; } = AppointmentStatuses.Scheduled;
    public string? Notes { get; set; }
    public bool IsLeave { get; set; }
    public int Version { get; set; } = 1;

    public bool IsCancelled => Status == AppointmentStatuses.Cancelled;
}

public sealed class AppointmentInput
{
    public Guid BranchId { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid? BookingId { get; set; }
    public Guid? CustomerId { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string? Notes { get; set; }
    /// <summary>إجازة يوم كامل تُسجَّل بلا موعد محدد.</summary>
    public bool IsLeave { get; set; }
}

/// <summary>
/// حجز مؤكد يتأثر بتعديل دوام الموظف لأنه يقع خارج الوقت الجديد؛ يُعرض في رسالة التنبيه
/// قبل التأكيد، ثم يعود مسودة بلا موظف مسؤول وتُحرَّر كمياته المحجوزة.
/// </summary>
public sealed class AppointmentImpactBooking
{
    public Guid BookingId { get; set; }
    public string? BookingNo { get; set; }
    public string? CustomerName { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
}

/// <summary>نتيجة تعديل دوام الموظف: الموعد المحدَّث وعدد الحجوزات المؤكدة التي أُعيدت مسودة.</summary>
public sealed class AppointmentUpdateResult
{
    public Appointment Appointment { get; set; } = default!;
    public int RevertedBookings { get; set; }
}
