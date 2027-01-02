namespace Ubp.Core.Models;

public sealed class ShiftCollectionRow
{
    public string CustomerName { get; set; } = "";
    /// <summary>عميل السطر الحقيقي إن وجد — زر رصيد الخدمات في تقرير الشفت.
    /// فارغ لصفوف بلا عميل ولصف تصحيح التحويل بين عميلتين.</summary>
    public Guid? CustomerId { get; set; }
    /// <summary>الكود الورقي للعميلة من حقلها المخصص — يظهر بخط صغير في صف ثانٍ تحت اسمها.</summary>
    public string? CustomerPaperCode { get; set; }
    public string? TreasuryType { get; set; }
    /// <summary>كود الخزينة واسمها بنفس صيغة جدول عدّ النقدية — 0220.</summary>
    public string? TreasuryCode { get; set; }
    public string? TreasuryName { get; set; }
    public decimal Collected { get; set; }
    /// <summary>عمولة التحصيل المخصومة من الخزينة وتُضاف للمصروف — 0080.</summary>
    public decimal Fee { get; set; }
    public decimal Revenue { get; set; }
    public decimal Quantity { get; set; }
    public decimal MeterUnits { get; set; }
    /// <summary>اسم الجهاز المنفذ عليه — يظهر بخط صغير تحت عدد البلصات.</summary>
    public string? DeviceName { get; set; }
    public string? EmployeeName { get; set; }
    /// <summary>الصنف/الخدمة المنفَّذة — ظهور كل حركة تنفيذ بسطر مستقل — 0083.</summary>
    public string? ItemName { get; set; }
    /// <summary>سعر وحدة الخدمة المنفَّذة — 0083.</summary>
    public decimal UnitPrice { get; set; }
    /// <summary>مصدر الداتا للسطر: تحصيل/قبض، فاتورة بيع، تنفيذ خدمة محجوزة/علاجية، خدمات محولة.</summary>
    public string? Source { get; set; }
    /// <summary>الموظف المتسبب في شكوى مرتبطة بالخدمة (يختلف عن منفّذ الخدمة).</summary>
    public string? ComplaintEmployeeName { get; set; }
    /// <summary>معرف المتسبب — تقنيع اللقطة بمعرفه لا باسمه حتى لا يُقنَّع متشابه الاسم.</summary>
    public Guid? ComplaintEmployeeId { get; set; }

    // ---- حالة سداد الخدمة المحجوزة (0281) ----
    /// <summary>بند الحجز المرتبط بالسطر (لربط سطر التنفيذ بحالة سداده).</summary>
    public Guid? BookingLineId { get; set; }
    public Guid? BookingId { get; set; }
    /// <summary>صنف/خدمة السطر ومنفّذه — مفتاح تجميع تقرير الشفت.</summary>
    public Guid? ItemId { get; set; }
    public Guid? EmployeeId { get; set; }
    /// <summary>طرق الدفع تحت مبلغ التحصيل عند تعدد الخزائن في السطر المجمّع.</summary>
    public string? TreasuryBreakdown { get; set; }
    /// <summary>paid / unpaid — يُحسب من: (المتبقي × سعر الوحدة) مقابل متبقي الحجز.</summary>
    public string? PaymentStatus { get; set; }
    /// <summary>المستحق على العميل لنفس الخدمة = متبقي الحجز بالكامل (كما اتُّفق).</summary>
    public decimal DueAmount { get; set; }
    /// <summary>تاريخ شراء الخدمة (تاريخ الحجز).</summary>
    public DateTime? PurchaseDate { get; set; }
    public bool IsUnpaid => PaymentStatus == ShiftPaymentStatuses.Unpaid;

    // ---- علامة Audit (0317) ----
    /// <summary>هوية الصف الثابتة داخل الشفت من مصدر حركته، لا ترتيب العرض.</summary>
    public string? AuditKey { get; set; }
    public bool AuditMarked { get; set; }
    public string? AuditMarkedByName { get; set; }
    public DateTimeOffset? AuditMarkedAt { get; set; }
}

/// <summary>حالات سداد الخدمة في تقرير الشفت — 0281.</summary>
public static class ShiftPaymentStatuses
{
    public const string Paid = "paid";
    public const string Unpaid = "unpaid";
}

/// <summary>
/// خدمة محجوزة غير مسددة تُعرض في قسم الملاحظات أسفل تقرير الشفت (0281):
/// اسم العميل، الخدمة، تاريخ الشراء، والمبلغ المستحق على العميل — بلا تعديل من المستخدم.
/// </summary>
public sealed class ShiftUnpaidServiceRow
{
    public Guid BookingLineId { get; set; }
    public Guid BookingId { get; set; }
    public string? CustomerName { get; set; }
    public string? ItemName { get; set; }
    public string? EmployeeName { get; set; }
    /// <summary>معرف المنفّذ — تقنيع اللقطة بمعرفه لا باسمه.</summary>
    public Guid? EmployeeId { get; set; }
    public DateTime? PurchaseDate { get; set; }
    public decimal RemainingQty { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal DueAmount { get; set; }
}

public sealed class ShiftExpenseRow
{
    public string? TreasuryType { get; set; }
    public string? TreasuryName { get; set; }
    /// <summary>كود الخزينة — يُعرض «الكود — الاسم» كما في جدول عدّ النقدية.</summary>
    public string? TreasuryCode { get; set; }
    public decimal Amount { get; set; }
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public string? Description { get; set; }
    public string Status { get; set; } = "DRAFT";

    // ---- علامة Audit (0317) ----
    /// <summary>هوية الصف الثابتة داخل الشفت من مستنده/مصدره المجمع.</summary>
    public string? AuditKey { get; set; }
    public bool AuditMarked { get; set; }
    public string? AuditMarkedByName { get; set; }
    public DateTimeOffset? AuditMarkedAt { get; set; }
}

public sealed class ShiftMeterMovementRow
{
    public Guid AssetId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public decimal Opening { get; set; }
    public decimal Consumed { get; set; }
    /// <summary>من المستهلك: وحدات جلسات الموظفين (0330) — تمييز مصدر لا عمود جديد.</summary>
    public decimal EmployeeSessionUnits { get; set; }
    public decimal Closing { get; set; }
    /// <summary>القراءة الفعلية المدخلة يدوياً داخل الشفت — فارغة (null) ما لم تُدخل، والصفر المدخل صفر صراحة — 0348.</summary>
    public decimal? Actual { get; set; }
    /// <summary>الفرق الفيزيكي قبل تسوية البلصات: القراءة الفعلية ناقص آخر المدة.</summary>
    public decimal? PhysicalVariance => Actual is { } actual
        ? Math.Round(actual - Closing, 2, MidpointRounding.AwayFromZero) : null;
    private decimal? _snapshotVariance;
    /// <summary>
    /// عمود «الفرق» المعروض: الفرق الفيزيكي بعد إدخال البلصات المسوّاة في الحسبة،
    /// فيقترب من الصفر بقدر التسوية ولا يتجاوزه. قيمة اللقطة المجمدة القديمة
    /// تُقرأ كما حُفظت ولا يعاد حسابها بالمعادلة الجديدة.
    /// </summary>
    public decimal? Variance
    {
        get
        {
            if (_snapshotVariance is { } snapshot) return snapshot;
            if (PhysicalVariance is not { } physical) return null;
            var settled = Math.Min(Math.Abs(AdjustmentUnits), Math.Abs(physical));
            return Math.Round(physical - Math.Sign(physical) * settled, 2,
                MidpointRounding.AwayFromZero);
        }
        set => _snapshotVariance = value;
    }
    /// <summary>سعر وحدة العدّاد الافتراضي من ملف الأصل — 0231.</summary>
    public decimal MeterUnitPrice { get; set; }
    /// <summary>عدد تسويات الفرق المسجَّلة على هذا الشفت لهذا الجهاز (موظفون) — 0233.</summary>
    public int AdjustmentCount { get; set; }
    public decimal AdjustmentUnits { get; set; }
    public decimal AdjustmentTotal { get; set; }
    /// <summary>draft إذا كان أي قيد تسوية مسودة، وإلا posted — 0233.</summary>
    public string? AdjustmentEntryStatus { get; set; }
    // ---- علامة Audit (0319): الهوية عداد+فرع+شفت ----
    public bool AuditMarked { get; set; }
    public string? AuditMarkedByName { get; set; }
    public DateTimeOffset? AuditMarkedAt { get; set; }
}

public sealed class ShiftReviewItem
{
    public Guid Id { get; set; }
    public Guid ShiftId { get; set; }
    public string ScreenCode { get; set; } = "";
    public string EntityType { get; set; } = "";
    public Guid EntityId { get; set; }
    public string? DocNo { get; set; }
    public DateTime? DocDate { get; set; }
    public string? PartyName { get; set; }
    public decimal Amount { get; set; }
    public string DocStatus { get; set; } = "draft";
    public string Status { get; set; } = ShiftReviewStatuses.Pending;
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewedBy { get; set; }
}

public sealed class CashHandover
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public Guid TreasuryId { get; set; }
    public string TreasuryCode { get; set; } = "";
    public string TreasuryName { get; set; } = "";
    public string TreasuryType { get; set; } = TreasuryTypes.Cash;
    public Guid ClearingAccountId { get; set; }
    public string AccountCode { get; set; } = "";
    public string AccountName { get; set; } = "";
    public decimal Amount { get; set; }
    /// <summary>عمولة التسليم (تُرحَّل على حساب عمولة الخزينة) — 0082.</summary>
    public decimal CommissionAmount { get; set; }
    public DateTime DocDate { get; set; }
    public string? Notes { get; set; }
    /// <summary>الشفت المستهدف إن كان تسليمًا فائتًا (0382)، وإلا فارغ.</summary>
    public Guid? ShiftId { get; set; }
}

public sealed class CashHandoverInput
{
    public Guid BranchId { get; set; }
    public Guid TreasuryId { get; set; }
    public Guid ClearingAccountId { get; set; }
    public decimal Amount { get; set; }
    /// <summary>عمولة التسليم (اختيارية) — تُضاف لمصروفات الشفت وتُرحَّل على حساب عمولة الخزينة.</summary>
    public decimal CommissionAmount { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }
    /// <summary>عملية فائتة: الشفت المغلق تحت المراجعة المستهدف صراحةً (0382).</summary>
    public Guid? MissedShiftId { get; set; }
    /// <summary>سبب الإضافة الفائتة الإلزامي، يوثق في سجل الأنشطة (0382).</summary>
    public string? MissedReason { get; set; }
}

/// <summary>تحويل بين خزينتين من مصروفات التشغيل (0363): سند تحويل
/// مسودة مرتبط بالشفت المفتوح، أثره فوري ويرحّل مع اعتماد الشفت.</summary>
public sealed class TreasuryTransferInput
{
    public Guid BranchId { get; set; }
    public Guid FromTreasuryId { get; set; }
    public Guid ToTreasuryId { get; set; }
    public decimal Amount { get; set; }
    public string? Notes { get; set; }
}

public sealed class ShiftTreasuryBalance
{
    public Guid TreasuryId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public decimal Balance { get; set; }
}

public sealed class ShiftMeterBalance
{
    public Guid AssetId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public decimal Value { get; set; }
}

public sealed class ShiftDraftPosting
{
    public Guid EntryId { get; set; }
    public string SourceType { get; set; } = "";
    public string SourceLabel { get; set; } = "";
    public string? DocNo { get; set; }
    public DateTime EntryDate { get; set; }
    public string Description { get; set; } = "";
    public decimal Amount { get; set; }
    public string? PartyName { get; set; }
}
