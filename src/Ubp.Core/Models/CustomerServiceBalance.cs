namespace Ubp.Core.Models;

/// <summary>
/// رصيد عميل من الخدمات في فرع واحد، بنفس منطق شاشة الخدمات المحجوزة
/// (<c>v_customer_reservations</c> للكميات و<c>v_customer_line_paid</c> للمدفوع والمستحق).
/// يعرض الحوار عموداً واحداً «مبالغ غير مسددة» بمبلغ موقّع لكل خدمة:
/// موجب إذا على العميل مبلغ غير مسدد، وصفر إذا سدد قيمة الحجز حتى لو عنده
/// كمية متبقية مدفوعة مقدماً، وسالب فقط بقدر زيادة مدفوعة فوق قيمة الحجز.
/// </summary>
public sealed class CustomerServiceBalance
{
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    /// <summary>الكود الورقي من الحقل المخصص للعميلة، يُعرض تحت اسمها في الحوار.</summary>
    public string? CustomerPaperCode { get; set; }
    /// <summary>رقم تليفون العميلة، يُعرض تحت اسمها في الحوار.</summary>
    public string? CustomerPhone { get; set; }
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public IReadOnlyList<CustomerServiceBalanceRow> Rows { get; set; } =
        Array.Empty<CustomerServiceBalanceRow>();
    /// <summary>
    /// مصدر الرصيد المعروض: <c>live</c> رصيد حالي أثناء شفت مفتوح،
    /// <c>close_snapshot</c> لقطة محفوظة لحظة إغلاق الشفت،
    /// <c>legacy_snapshot</c> لقطة رصيد حالي حُفظت لشفت قديم عند أول فتح
    /// لتقريره بعد التحديث، <c>live_not_in_snapshot</c> عميل ظهر في التقرير
    /// بعد اللقطة فالمعروض رصيده الحالي بتنبيه صريح.
    /// </summary>
    public string Source { get; set; } = CustomerBalanceSources.Live;
    /// <summary>جيل اللقطة داخل الشفت؛ إعادة الفتح تجعله سابقاً وإعادة الإغلاق جيلاً جديداً.</summary>
    public int? Generation { get; set; }
    /// <summary>وقت إغلاق الشفت الذي تخصه اللقطة.</summary>
    public DateTimeOffset? ShiftClosedAt { get; set; }
    /// <summary>وقت حفظ اللقطة الفعلي — للإغلاق هو وقت الإغلاق، وللقديم وقت أول فتح.</summary>
    public DateTimeOffset? CapturedAt { get; set; }
    /// <summary>من أغلق الشفت، أو من فتح تقرير الشفت القديم أول مرة فحُفظت لقطته.</summary>
    public string? CapturedByName { get; set; }
    /// <summary>إجمالي «ليه» عبر كل الخدمات.</summary>
    public decimal TotalDueToCustomer => Rows.Sum(r => r.DueToCustomer);
    /// <summary>إجمالي «عليه» عبر كل الخدمات.</summary>
    public decimal TotalDueFromCustomer => Rows.Sum(r => r.DueFromCustomer);
    /// <summary>
    /// رصيد «دفعة مقدمة غير مخصصة» للعميل في هذا الفرع وحده — بند مستقل
    /// منفصل عن غير المسدد والرصيد المدفوع على الخدمات — 0358/0359.
    /// </summary>
    public decimal UnallocatedAdvanceAmount { get; set; }
    /// <summary>إجمالي «مبالغ غير مسددة» الموقّع عبر الخدمات.</summary>
    public decimal TotalUnpaidAmount => Rows.Sum(r => r.UnpaidAmount);
}

/// <summary>رصيد خدمة واحدة مجمّعاً عبر حجوزات العميل في الفرع.</summary>
public sealed class CustomerServiceBalanceRow
{
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = "";
    public string ItemName { get; set; } = "";
    /// <summary>الكمية المتبقية بنفس معيار شاشة الخدمات المحجوزة.</summary>
    public decimal RemainingQty { get; set; }
    /// <summary>«ليه»: مدفوع مقدماً مقابل كمية متبقية + زيادة مدفوعة فوق قيمة الحجز.</summary>
    public decimal DueToCustomer { get; set; }
    /// <summary>«عليه»: غير المحصل من قيمة الخدمة كما في شاشة الخدمات المحجوزة.</summary>
    public decimal DueFromCustomer { get; set; }
    /// <summary>زيادة مدفوعة فوق قيمة الحجز فقط، دون قيمة الكمية المتبقية المدفوعة.</summary>
    public decimal OverpaidAmount { get; set; }
    /// <summary>
    /// «مبالغ غير مسددة» المعروضة: غير المحصل ناقص الزيادة المدفوعة فقط.
    /// المسدد مع كمية متبقية يظهر صفراً، والسالب للزيادة المدفوعة وحدها.
    /// </summary>
    public decimal UnpaidAmount => DueFromCustomer - OverpaidAmount;
}

/// <summary>مصادر رصيد العميل المعروض من تقرير الشفت.</summary>
public static class CustomerBalanceSources
{
    public const string Live = "live";
    public const string CloseSnapshot = "close_snapshot";
    public const string LegacySnapshot = "legacy_snapshot";
    public const string RepairSnapshot = "repair_snapshot";
    public const string ReviewEditSnapshot = "review_edit_snapshot";
    public const string LiveNotInSnapshot = "live_not_in_snapshot";
}

/// <summary>
/// سطر حجز واحد مكوّن لرصيد العميل — نفس حساب شاشة الخدمات المحجوزة،
/// ويُحفظ كما هو في لقطة إغلاق الشفت للمطابقة والتدقيق.
/// </summary>
public sealed class CustomerServiceBalanceLine
{
    public Guid CustomerId { get; set; }
    public Guid BookingId { get; set; }
    public string? BookingNo { get; set; }
    public DateTime? BookingDate { get; set; }
    public Guid BookingLineId { get; set; }
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = "";
    public string ItemName { get; set; } = "";
    public decimal UnitPrice { get; set; }
    public decimal RemainingQty { get; set; }
    /// <summary>غير المحصل من قيمة السطر («عليه»).</summary>
    public decimal UncollectedAmount { get; set; }
    /// <summary>نصيب السطر من زيادة مدفوعة فوق قيمة الحجز فقط.</summary>
    public decimal OverpaidAmount { get; set; }
    /// <summary>مدفوع مقدماً مقابل كمية متبقية + الزيادة المدفوعة.</summary>
    public decimal DueToCustomer { get; set; }
    /// <summary>«مبالغ غير مسددة» الموقعة للسطر: غير المحصل ناقص الزيادة فقط.</summary>
    public decimal UnpaidAmount => UncollectedAmount - OverpaidAmount;
}
