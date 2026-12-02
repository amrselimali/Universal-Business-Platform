namespace Ubp.Core.Models;

/// <summary>
/// طلب **تصحيح سعر** بند خدمة محجوزة (بعد التثبيت أو بعد اعتماد المراجعة):
/// يُعدَّل سعر الوحدة على بند الحجز، ويُرحَّل **قيد تسوية مستقل** بقيمة الفرق
/// (عميل مدين/إيراد دائن عند الزيادة، والعكس عند التخفيض) — 0237.
/// </summary>
public sealed class BookingPriceAdjustmentInput
{
    public Guid BookingId { get; set; }
    /// <summary>بند الحجز المطلوب تصحيح سعره (إلزامي).</summary>
    public Guid LineId { get; set; }
    /// <summary>السعر الجديد للوحدة (>= 0).</summary>
    public decimal NewUnitPrice { get; set; }
    /// <summary>سبب التصحيح — إلزامي للتوثيق.</summary>
    public string Reason { get; set; } = "";
    public DateTime AdjustedAt { get; set; } = DateTime.Today;
}

/// <summary>نتيجة تصحيح السعر: الأسعار والإجماليات والفرق والقيد الناتج — 0237.</summary>
public sealed class BookingPriceAdjustment
{
    public Guid Id { get; set; }
    public string DocNo { get; set; } = "";
    public Guid BookingId { get; set; }
    public Guid LineId { get; set; }
    public Guid BranchId { get; set; }
    public Guid? CustomerId { get; set; }
    public DateTime AdjustedAt { get; set; }
    public decimal OldUnitPrice { get; set; }
    public decimal NewUnitPrice { get; set; }
    public decimal OldTotal { get; set; }
    public decimal NewTotal { get; set; }
    /// <summary>الفرق على إجمالي البند (موجب زيادة / سالب تخفيض).</summary>
    public decimal DiffAmount { get; set; }
    public string Reason { get; set; } = "";
    public Guid? JournalEntryId { get; set; }
}
