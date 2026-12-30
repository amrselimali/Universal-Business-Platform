namespace Ubp.Core.Models;

/// <summary>بيانات عميل شاشة تسوية حساب الخدمات المحجوزة.</summary>
public sealed class BookingSettlementSheet
{
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    public string CustomerCode { get; set; } = "";
    public string? CustomerPhone { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    /// <summary>رقم آخر حجز/الكود الورقي المعروض أعلى شاشة التسوية.</summary>
    public string? PaperCode { get; set; }
    /// <summary>رصيد «دفعة مقدمة غير مخصصة» لفرع التسوية وحده — بند مستقل
    /// منفصل عن الرصيد المدفوع غير المستهلك على الخدمات — 0361.</summary>
    public decimal UnallocatedAdvanceAmount { get; set; }
    public bool CanUseUnallocatedAdvance { get; set; }
    public bool CanRefundUnallocatedAdvance { get; set; }
    /// <summary>تحويل رصيد الخدمات المسوّاة إلى دفعة مقدمة غير مخصصة — 0365.</summary>
    public bool CanDepositUnallocatedAdvance { get; set; }
    public List<BookingSettlementSheetRow> Lines { get; set; } = new();
}

/// <summary>سطر خدمة محجوزة قابلة للتسوية: له كمية متبقية أكبر من صفر.</summary>
public sealed class BookingSettlementSheetRow
{
    public Guid BookingId { get; set; }
    public Guid BookingLineId { get; set; }
    public Guid ItemId { get; set; }
    public string? BookingNo { get; set; }
    public DateTime BookingDate { get; set; }
    public string ItemCode { get; set; } = "";
    public string ItemName { get; set; } = "";
    public decimal BookedQty { get; set; }
    /// <summary>الكمية المحجوزة الفعلية (بعد صافي التحويل) كما في شاشة الخدمات المحجوزة.</summary>
    public decimal ReservedQty { get; set; }
    public decimal ConsumedQty { get; set; }
    /// <summary>الكمية المستهلكة فعليًا (منفَّذ/مفوتر + محوَّل صادر + مسوّى)، بلا محوَّل وارد سالب.</summary>
    public decimal RefundableConsumedQty { get; set; }
    public decimal RemainingQty { get; set; }
    public decimal UnitPrice { get; set; }
    /// <summary>الجزء المنسوب لهذا السطر من المدفوع/الدفعة المقدمة للحجز.</summary>
    public decimal PaidAmount { get; set; }
    public decimal RemainingValue { get; set; }
    /// <summary>المنفَّذ/المفوتر + المحوَّل صادرًا فقط، بلا المسوّى سابقًا:
    /// إعادة تسعيره بسعر خارج العرض تدخل مجمع التسوية مرة واحدة — 0373.</summary>
    public decimal ExecutedTransferredQty { get; set; }
    /// <summary>ما أُخذ فعلًا في تسويات سابقة على نفس السطر، حتى لا يُحسب
    /// نصيب المسدد مرتين عند تسوية جزئية ثم تسوية الباقي — 0373.</summary>
    public decimal PriorSettledRefundAmount { get; set; }
    /// <summary>ما رُحّل من إعادة تسعير المنفذ في تسويات سابقة على نفس السطر.</summary>
    public decimal PriorRevenueAdjustment { get; set; }
}

/// <summary>
/// حسابات تسوية العميل. الكمية المحوَّلة «واردًا» تكون سالبة في المستهلك،
/// ولا تدخل في حساب المسترد؛ وإلا تُضاف قيمتها مرة أخرى ويحدث تكرار.
/// </summary>
public static class BookingSettlementMath
{
    /// <summary>الكمية التي يترتب عليها استهلاك/استرداد: لا تُخصم الكمية المحوَّلة واردًا.</summary>
    public static decimal RefundableConsumed(decimal deliveredOrInvoicedQty,
        decimal transferredQty, decimal settledQty) => Math.Max(deliveredOrInvoicedQty, 0) +
        Math.Max(transferredQty, 0) + Math.Max(settledQty, 0);

    public static decimal Refund(decimal paidAmount, decimal externalUnitPrice,
        decimal consumedQty) => Math.Round(paidAmount -
        externalUnitPrice * Math.Max(consumedQty, 0), 2, MidpointRounding.AwayFromZero);

    /// <summary>
    /// مجمع مستحق السطر القابل للتسوية على كميته المتبقية كلها: نصيب السطر
    /// من المسدد، ناقص المنفَّذ/المحوَّل صادرًا بسعر خارج العرض، ناقص ما
    /// أُخذ فعلًا في تسويات سابقة على نفس السطر — 0373. تسوية الكمية
    /// المتبقية كلها تأخذ المجمع كله كما قبل، والجزئية تأخذ نصيبها التناسبي.
    /// </summary>
    public static decimal Pool(decimal paidAmount, decimal externalUnitPrice,
        decimal executedTransferredQty, decimal priorSettledRefundAmount) =>
        Math.Round(paidAmount - externalUnitPrice * Math.Max(executedTransferredQty, 0)
                   - priorSettledRefundAmount, 2, MidpointRounding.AwayFromZero);

    /// <summary>نصيب كمية التسوية التناسبي من مبلغ على الكمية المتبقية كلها.
    /// الكمية الكاملة (أو سطر بلا متبقٍ) تأخذ المبلغ كله بلا تقريب تناسبي.</summary>
    public static decimal Share(decimal amount, decimal settlementQty,
        decimal remainingQty) =>
        remainingQty <= 0 || settlementQty >= remainingQty
            ? Math.Round(amount, 2, MidpointRounding.AwayFromZero)
            : Math.Round(amount * settlementQty / remainingQty, 2,
                MidpointRounding.AwayFromZero);
}

public sealed class BookingSettlementLineInput
{
    public Guid BookingId { get; set; }
    public Guid BookingLineId { get; set; }
    /// <summary>سعر الوحدة خارج العرض — يُدخل يدويًا في شاشة التسوية.</summary>
    public decimal ExternalUnitPrice { get; set; }
    /// <summary>كمية التسوية لهذا السطر — 0373: أكبر من صفر وبحد أقصى
    /// الكمية المتبقية، وبلا قيمة تعني المتبقية كلها كما قبل.</summary>
    public decimal? SettlementQty { get; set; }
}

public sealed class BookingSettlementInput
{
    public Guid BranchId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid TreasuryId { get; set; }
    /// <summary>refund = استرداد من خزينة، new_booking = حجز عرض جديد بالقيمة
    /// المستحقة، unallocated_advance = تحويل إلى دفعة مقدمة غير مخصصة — 0365،
    /// account = تسوية على حساب محاسبي يختاره صاحب المشروع — 0366.</summary>
    public string SettlementType { get; set; } = BookingSettlementTypes.Refund;
    /// <summary>الحساب المحاسبي المقابل لمقدمات العميلة في تسوية «على حساب» — 0366.</summary>
    public Guid AccountId { get; set; }
    /// <summary>الفرع الهدف في «تحويل لفرع آخر» — 0379.</summary>
    public Guid TargetBranchId { get; set; }
    /// <summary>العميلة الجديدة المكوّدة في الفرع الهدف — 0379.</summary>
    public Guid TargetCustomerId { get; set; }
    /// <summary>مبلغ «دفعة مقدمة غير مخصصة» المنقول مع التحويل لفرع آخر — 0379.</summary>
    public decimal TransferUnallocatedAdvanceAmount { get; set; }
    public Guid NewBookingItemId { get; set; }
    public Guid NewBookingUnitId { get; set; }
    public decimal NewBookingQuantity { get; set; }
    public decimal NewBookingUnitPrice { get; set; }
    public string? NewBookingNotes { get; set; }
    /// <summary>تأجيل الفرق المستحق على العميل عند شراء خدمة أخرى أكبر من مستحقه:
    /// لا تحصيل خزينة وقت التسوية، ويبقى الفرق مستحقًا على الحجز الجديد.</summary>
    public bool DeferDifference { get; set; }
    /// <summary>مبلغ يُستخدم من «دفعة مقدمة غير مخصصة» لفرع التسوية لتغطية
    /// فرق الخدمة الجديدة، بلا حركة خزينة جديدة — 0361.</summary>
    public decimal UnallocatedAdvanceUseAmount { get; set; }
    /// <summary>سطور عروض متعددة في الحجز الجديد — 0105.</summary>
    public List<NewBookingLineInput> NewBookingLines { get; set; } = new();
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }
    public List<BookingSettlementLineInput> Lines { get; set; } = new();
}

public sealed class NewBookingLineInput
{
    public Guid ItemId { get; set; }
    public Guid UnitId { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public string? Notes { get; set; }
}

public static class BookingSettlementTypes
{
    public const string Refund = "refund";
    public const string NewBooking = "new_booking";
    public const string UnallocatedAdvance = "unallocated_advance";
    public const string Account = "account";
    public const string BranchTransfer = "branch_transfer";
}

public sealed class BookingSettlementResult
{
    public Guid SettlementId { get; set; }
    public Guid VoucherId { get; set; }
    public string? VoucherNo { get; set; }
    public Guid? NewBookingId { get; set; }
    public string? NewBookingNo { get; set; }
    public decimal TotalRefund { get; set; }
    public decimal UnallocatedAdvanceUseAmount { get; set; }
    public decimal TotalSettledQty { get; set; }
    public int LinesCount { get; set; }
}

/// <summary>سطر إيصال تسوية حساب عميل للعرض والطباعة.</summary>
public sealed class BookingSettlementReceiptLine
{
    public string ItemName { get; set; } = "";
    public decimal SettledQty { get; set; }
    public decimal RemainingQty { get; set; }
    public decimal ExternalUnitPrice { get; set; }
    public decimal RefundAmount { get; set; }
}

/// <summary>استرداد نقدي جزئي/كلي من «دفعة مقدمة غير مخصصة» من تسوية العميلة — 0361.</summary>
public sealed class UnallocatedAdvanceRefundInput
{
    public Guid BranchId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid TreasuryId { get; set; }
    public decimal Amount { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }
}

public sealed class UnallocatedAdvanceRefundResult
{
    public Guid VoucherId { get; set; }
    public decimal Amount { get; set; }
    public decimal RemainingBalance { get; set; }
}

/// <summary>حالة قديمة لفرق تسوية محصّل غير مخصص على الحجز الجديد — 0323.</summary>
public class SettlementDifferenceRepairRow
{
    public Guid SettlementId { get; set; }
    public DateTime DocDate { get; set; }
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    public Guid NewBookingId { get; set; }
    public string? NewBookingNo { get; set; }
    public Guid? VoucherId { get; set; }
    public string? VoucherNo { get; set; }
    public decimal OfferTotal { get; set; }
    public decimal DepositAmount { get; set; }
    public decimal CollectedDifference { get; set; }
    public decimal DueBefore { get; set; }
    public decimal DueAfter { get; set; }
    public bool IsEligible { get; set; }
    public string ReasonCode { get; set; } = "";
}

public sealed class SettlementDifferenceRepairResult
{
    public int SettlementsApplied { get; set; }
    public int AllocationsCreated { get; set; }
    public decimal AllocatedAmount { get; set; }
    public int Exceptions { get; set; }
}
