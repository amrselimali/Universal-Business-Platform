namespace Ubp.Core.Models;

/// <summary>
/// جلسة موظف من نقطة البيع (0280): صنف أو خدمة تُسجَّل فورًا على **حساب الموظف** في الشفت
/// والفاتورة، وقيدها يبقى مسودة مربوطة بالشفت حتى اعتماد المراجعة. التحصيل = المبلغ المسجل
/// على حساب الموظف (ليس نقدية، ولا يمس أي خزينة). المنتج يُخصم من مخزن نقطة البيع
/// المختار عند اعتماد المراجعة (0282)، والخدمة بلا حركة مخزون.
/// </summary>
public static class EmployeeSessionStatuses
{
    public const string Draft = "draft";
    public const string Posted = "posted";
    public const string Cancelled = "cancelled";
}

public sealed class EmployeeSession
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public Guid? ShiftId { get; set; }
    public Guid? BookingId { get; set; }
    public Guid? CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public Guid? CartToken { get; set; }
    public string? DocNo { get; set; }
    public DateTime SessionDate { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeName { get; set; } = "";
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = "";
    public Guid UnitId { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal TaxRate { get; set; }
    public bool PriceIncludesTax { get; set; }
    public decimal NetAmount { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal TotalAmount { get; set; }
    /// <summary>الحساب المدين على الموظف (من إعدادات الحسابات وقت التسجيل).</summary>
    public Guid AccountId { get; set; }
    public string? AccountName { get; set; }
    public Guid? JournalEntryId { get; set; }
    /// <summary>مخزن خصم المنتج (مخزن نقطة البيع المختار) — null للخدمات (0282).</summary>
    public Guid? WarehouseId { get; set; }
    /// <summary>مستند صرف المخزون بعد اعتماد المراجعة — null قبل الخصم وللخدمات.</summary>
    public Guid? StockDocumentId { get; set; }
    /// <summary>جهاز العداد المستخدم في الجلسة عند ارتباط الصنف بعداد (0330).</summary>
    public Guid? MeteredAssetId { get; set; }
    public string? MeteredAssetName { get; set; }
    /// <summary>وحدات العداد المستهلكة — خلية مستقلة عن كمية الجلسة (0330).</summary>
    public decimal MeterUnits { get; set; }
    /// <summary>تكلفة المخزون المصروفة للمنتج (تتحدث بفروق تعديل الكمية بعد الترحيل).</summary>
    public decimal StockCost { get; set; }
    /// <summary>draft = لم تُرحَّل بعد (تترحّل مع اعتماد الشفت)، posted = مُرحَّلة.</summary>
    public string Status { get; set; } = EmployeeSessionStatuses.Draft;
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>الكمية المعروضة بمنزلتين (نفس تقريب نقطة البيع).</summary>
    public decimal Qty2 => Math.Round(Quantity, 2, MidpointRounding.AwayFromZero);
    public string Display => $"{EmployeeName} — {ItemName} × {Qty2:0.##}";
}

/// <summary>طلب تسجيل جلسة موظف من نقطة البيع.</summary>
public sealed class EmployeeSessionInput
{
    public Guid BranchId { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid ItemId { get; set; }
    public decimal Quantity { get; set; } = 1;
    /// <summary>سعر الوحدة؛ الصفر يعني استخدام سعر الصنف/الخدمة الافتراضي.</summary>
    public decimal UnitPrice { get; set; }
    /// <summary>مخزن نقطة البيع المختار — إجباري للمنتج (يُخصم منه عند اعتماد المراجعة).</summary>
    public Guid? WarehouseId { get; set; }
    /// <summary>الجهاز المختار — إجباري فقط إن كان الصنف مرتبطاً بعداد (0330).</summary>
    public Guid? MeteredAssetId { get; set; }
    /// <summary>وحدات العداد — مستقلة عن Quantity ولا تُستنتج منها (0330).</summary>
    public decimal MeterUnits { get; set; }
    /// <summary>رقم فاتورة نقطة البيع الحالية (يجمع جلسات نفس الفاتورة قبل الحفظ).</summary>
    public Guid? CartToken { get; set; }
    /// <summary>عميل الفاتورة إن اختير (يُربط بالجلسة للعرض في الشفت).</summary>
    public Guid? CustomerId { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }
}
