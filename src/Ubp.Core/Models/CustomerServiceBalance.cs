namespace Ubp.Core.Models;

/// <summary>
/// رصيد عميل من الخدمات في فرع واحد، بنفس منطق شاشة الخدمات المحجوزة
/// (<c>v_customer_reservations</c> للكميات و<c>v_customer_line_paid</c> للمدفوع والمستحق).
/// «ليه» = قيمة الكمية المتبقية المدفوعة مقدماً + أي زيادة مدفوعة فوق قيمة الحجز،
/// و«عليه» = غير المحصل كما تعرضه الشاشة. الاتجاهان منفصلان ولا يُخصم أحدهما من الآخر.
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
}
