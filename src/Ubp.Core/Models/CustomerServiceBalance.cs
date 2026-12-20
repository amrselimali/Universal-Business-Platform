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
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public IReadOnlyList<CustomerServiceBalanceRow> Rows { get; set; } =
        Array.Empty<CustomerServiceBalanceRow>();
    /// <summary>إجمالي «ليه» عبر كل الخدمات.</summary>
    public decimal TotalDueToCustomer => Rows.Sum(r => r.DueToCustomer);
    /// <summary>إجمالي «عليه» عبر كل الخدمات.</summary>
    public decimal TotalDueFromCustomer => Rows.Sum(r => r.DueFromCustomer);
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
