namespace Ubp.Core.Models;

/// <summary>
/// معادلات تسعير سطر نقطة البيع (0221): «السعر» و«الإجمالي» بديلان لبعضهما — المصدر المرسَل إلى
/// الخادم هو سعر الوحدة، ويُشتق من الإجمالي المُدخل ليعطي نفس الإجمالي بعد الحساب.
/// </summary>
public static class PosPricing
{
    /// <summary>الإجمالي (شامل الضريبة) من سعر الوحدة × الكمية.</summary>
    public static decimal TotalFromPrice(decimal unitPrice, decimal quantity, decimal taxRate,
        bool priceIncludesTax)
    {
        var gross = Math.Round(quantity * unitPrice, 2, MidpointRounding.AwayFromZero);
        if (taxRate <= 0 || priceIncludesTax) return gross;
        var tax = Math.Round(gross * taxRate / 100m, 2, MidpointRounding.AwayFromZero);
        return Math.Round(gross + tax, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// سعر الوحدة المشتق من «الإجمالي» المُدخل (شامل الضريبة) = الإجمالي ÷ الكمية، ومقسومًا على
    /// (1 + نسبة الضريبة) عندما تُضاف الضريبة على السعر لا تكون داخله.
    /// </summary>
    public static decimal PriceFromTotal(decimal total, decimal quantity, decimal taxRate,
        bool priceIncludesTax)
    {
        total = Math.Max(total, 0);
        if (quantity <= 0) return 0m;
        var factor = priceIncludesTax || taxRate <= 0 ? 1m : 1m + taxRate / 100m;
        return Math.Round(total / quantity / factor, 9, MidpointRounding.AwayFromZero);
    }
}

public sealed class PosLineInput
{
    public Guid ItemId { get; set; }
    public Guid UnitId { get; set; }
    public decimal Quantity { get; set; } = 1;
    public decimal UnitPrice { get; set; }
    public decimal DiscountPercent { get; set; }
    public Guid? TaxId { get; set; }
    /// <summary>normal / gift / treatment — 0084.</summary>
    public string OperationType { get; set; } = ServiceOperationTypes.Normal;
    /// <summary>الموظف المسؤول عن الجلسة العلاجية — 0084.</summary>
    public Guid? EmployeeId { get; set; }
}

/// <summary>سطر تحصيل: خزينة + طريقة دفع + مبلغ — يجوز تعددها ولا يُشترط وجودها.</summary>
public sealed class PosPaymentInput
{
    public Guid TreasuryId { get; set; }
    public Guid TreasuryMethodId { get; set; }
    public decimal Amount { get; set; }
    public string? Reference { get; set; }
}

public sealed class PosCheckoutInput
{
    public Guid BranchId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid WarehouseId { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }

    /// <summary>تاريخ نهاية صلاحية العرض؛ الافتراضي 6 أشهر من اليوم.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>ترحيل مسودة: تُنشأ إيصالات القبض كمسودات بلا أي أثر على الحسابات.</summary>
    public bool DraftOnly { get; set; }

    /// <summary>
    /// صافي المبلغ الذي أكّده المستخدم صراحةً ليُضاف كدفعة مقدمة غير مخصصة
    /// للعميل في هذا الفرع — 0358. صفر = لا زيادة، وأي صافي مدفوع فوق
    /// قيمة الحجز بلا هذا التأكيد يُرفض.
    /// </summary>
    public decimal UnallocatedAdvanceAmount { get; set; }
    /// <summary>
    /// مبلغ يُسدَّد من رصيد «دفعة مقدمة غير مخصصة» للعميل في هذا الفرع
    /// كطريقة سداد بلا حركة خزينة — 0360.
    /// </summary>
    public decimal UnallocatedAdvanceUseAmount { get; set; }
    /// <summary>عملية فائتة: الشفت المغلق تحت المراجعة المستهدف صراحةً (0381).</summary>
    public Guid? MissedShiftId { get; set; }
    /// <summary>سبب الإضافة الفائتة الإلزامي، يوثق في سجل الأنشطة (0381).</summary>
    public string? MissedReason { get; set; }
    public List<PosLineInput> Lines { get; set; } = new();
    public List<PosPaymentInput> Payments { get; set; } = new();
}

public sealed class PosPaymentResult
{
    public Guid VoucherId { get; set; }
    public string? VoucherNo { get; set; }
    public Guid TreasuryId { get; set; }
    public decimal Amount { get; set; }
    public decimal Fee { get; set; }
    public int Lines { get; set; }
}

public sealed class ReceiptEditInput
{
    public Guid VoucherId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid TreasuryId { get; set; }
    public Guid TreasuryMethodId { get; set; }
    public decimal Amount { get; set; }
    public decimal FeeAmount { get; set; }
    public string? Notes { get; set; }
}

/// <summary>دفعة مقدمة من عميل مربوط بدكتور خارجي داخل شفت الدكتور (بلا خدمة محجوزة).</summary>
public sealed class AdvancePaymentInput
{
    public Guid BranchId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid TreasuryId { get; set; }
    /// <summary>اختياري: عند تركه فارغًا تُستخدم طريقة الخزينة الافتراضية (DEFAULT) — كإيصال عادي.</summary>
    public Guid TreasuryMethodId { get; set; }
    public decimal Amount { get; set; }
    public string? Notes { get; set; }
}

/// <summary>نتيجة سداد الدفعة المقدمة: إجمالي المدفوع، عمولة الخزينة المحمَّلة على العميل، والصافي.</summary>
public sealed class AdvancePaymentResult
{
    public Guid VoucherId { get; set; }
    public decimal Amount { get; set; }
    public decimal Fee { get; set; }
    public decimal Net => TreasuryFeeRules.Net(Amount, Fee);
}

/// <summary>نتيجة تعديل الإيصال: الإيصال المعدّل والعكسي وحاجة المستند للترحيل الفوري.</summary>
public sealed class ReceiptEditResult
{
    public Guid AdjustedId { get; set; }
    public Guid ReversalId { get; set; }
    /// <summary>الأصل كان مُرحّلًا قبل التعديل (يلزم عكسه محاسبيًا).</summary>
    public bool OriginalWasPosted { get; set; }
    /// <summary>لا يوجد شفت مفتوح لترحيل المستندات معه؛ تُرحَّل فورًا.</summary>
    public bool NeedsImmediatePosting { get; set; }
    /// <summary>هل أُنشئ الإيصال العكسي فعلًا (لا يُنشأ للبديل الملغى).</summary>
    public bool ReversalCreated { get; set; }
}

/// <summary>نتيجة حذف الإيصال: حذف فعلي للمسودة، أو إيصال عكسي للمُرحّل (بلا مساس بالقيود).</summary>
public sealed class ReceiptDeleteResult
{
    /// <summary>حُذف الإيصال فعليًا (كان مسودة).</summary>
    public bool Deleted { get; set; }
    /// <summary>الإيصال العكسي المُنشأ عند حذف إيصال مُرحّل.</summary>
    public Guid? ReversalId { get; set; }
    /// <summary>لا يوجد شفت لتُرحَّل معه المستندات؛ تُرحَّل فورًا.</summary>
    public bool NeedsImmediatePosting { get; set; }
}

public sealed class PosReceipt
{
    public Guid BookingId { get; set; }
    public string? BookingNo { get; set; }
    /// <summary>اسم العميل من بطاقته — يُطبع على الإيصال مهما كانت حالة الأصناف.</summary>
    public string? CustomerName { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>true = نُفِّذت السطور مباشرة داخل المعاملة (بيع مباشر)، لا مجرد حجز.</summary>
    public bool Executed { get; set; }

    /// <summary>
    /// true = يوجد سطر واحد على الأقل حُجز أولًا ويُنفَّذ لاحقًا؛ عندها فقط يظهر
    /// تاريخ انتهاء الصلاحية على الإيصال (البيع المباشر بالكامل بلا صلاحية).
    /// </summary>
    public bool HasReservedLines { get; set; }

    public decimal Total { get; set; }
    public decimal TaxTotal { get; set; }
    public decimal Paid { get; set; }
    /// <summary>صافي ما أُضيف كدفعة مقدمة غير مخصصة في هذه العملية — 0358.</summary>
    public decimal UnallocatedAdvanceAmount { get; set; }
    /// <summary>ما سُدِّد من رصيد الدفعة المقدمة غير المخصصة — 0360.</summary>
    public decimal UnallocatedAdvanceUseAmount { get; set; }
    public decimal FeeTotal { get; set; }
    public List<PosPaymentResult> Vouchers { get; set; } = new();
}
