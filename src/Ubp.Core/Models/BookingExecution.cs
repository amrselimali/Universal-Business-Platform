namespace Ubp.Core.Models;

public static class ExecutionTypes
{
    public const string Original = "ORIGINAL";
    public const string Reversal = "REVERSAL";
    public const string Adjusted = "ADJUSTED";
    /// <summary>ملحق جلسة منفذة: كمية صفر وإيراد وبلصات إضافية — 0374.</summary>
    public const string Supplement = "SUPPLEMENT";
}

public static class ExecutionStatuses
{
    public const string Draft = "draft";
    public const string Posted = "posted";
    public const string Cancelled = "cancelled";
    public const string Reversed = "reversed";
}

/// <summary>بيانات شاشة تنفيذ الحجز: قراءة فقط عدا الكمية ووحدات العدّاد.</summary>
public sealed class BookingExecutionPreview
{
    public Guid BookingId { get; set; }
    public Guid BookingLineId { get; set; }
    public string? BookingNo { get; set; }
    /// <summary>حالة الحجز المنفَّذ (confirmed/partially_delivered…) — 0213.</summary>
    public string? BookingStatus { get; set; }
    /// <summary>تاريخ حجز الموعد — 0213.</summary>
    public DateOnly? BookingDate { get; set; }
    /// <summary>الموظف المسؤول على الحجز — 0213.</summary>
    public Guid? AssignedEmployeeId { get; set; }
    public Guid BranchId { get; set; }
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string ItemType { get; set; } = "GOODS";
    /// <summary>طريقة تنفيذ الصنف: reserved (الافتراضي) أو direct (تجاوز قيود التنفيذ).</summary>
    public string ExecutionMode { get; set; } = ItemExecutionModes.Reserved;
    public Guid UnitId { get; set; }
    public string UnitName { get; set; } = "";
    public Guid WarehouseId { get; set; }
    public string WarehouseName { get; set; } = "";
    public decimal Quantity { get; set; }
    public decimal DeliveredQty { get; set; }
    public decimal CancelledQty { get; set; }
    public decimal ReservedQty { get; set; }
    public decimal RemainingQty { get; set; }
    public decimal UnitPrice { get; set; }
    public string? EmployeeName { get; set; }
    /// <summary>الموظف المسؤول المحلول (حجز/موعد) — يُستخدم في التحقق من فرع التنفيذ.</summary>
    public Guid? EmployeeId { get; set; }
    /// <summary>فرع الموظف المسؤول؛ NULL = موظف على مستوى الشركة (0091).</summary>
    public Guid? EmployeeBranchId { get; set; }
    public bool ItemIsMetered { get; set; }
    public IReadOnlyList<ExecutionMeterAsset> MeterAssets { get; set; } =
        Array.Empty<ExecutionMeterAsset>();
    public string UnitsColumnLabel { get; set; } = "عدد الوحدات";
    public Guid? ItemCategoryId { get; set; }
    public bool IsSelfie { get; set; }
    public Guid? SelfieDefaultEmployeeId { get; set; }
    public string? SelfieDefaultEmployeeName { get; set; }
}

public sealed class ExecutionMeterAsset
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? MeterType { get; set; }
    public decimal CurrentMeterValue { get; set; }
}

public sealed class BookingExecutionInput
{
    public Guid BookingLineId { get; set; }
    public decimal Quantity { get; set; }
    public Guid? MeteredAssetId { get; set; }
    public decimal MeterUnits { get; set; }
    public string UnitsColumnLabel { get; set; } = "";
    /// <summary>الموظف المنفّذ المختار من نافذة تنفيذ الخدمة (منفّذ الجلسة) — 0088.</summary>
    public Guid? EmployeeId { get; set; }
    /// <summary>عملية فائتة: الشفت المغلق تحت المراجعة المستهدف صراحةً (0381).</summary>
    public Guid? MissedShiftId { get; set; }
    /// <summary>سبب الإضافة الفائتة الإلزامي، يوثق في سجل الأنشطة (0381).</summary>
    public string? MissedReason { get; set; }
    /// <summary>
    /// تحصيل مع التنفيذ الفائت في نفس العملية: سند قبض مربوط بالشفت
    /// المستهدف وقيده مسودة ترحّل مع اعتماد مراجعته. صفر = بلا تحصيل.
    /// </summary>
    public decimal CollectionAmount { get; set; }
    public Guid? CollectionTreasuryId { get; set; }
    /// <summary>طريقة الدفع؛ فارغة = الطريقة الافتراضية للخزينة.</summary>
    public Guid? CollectionMethodId { get; set; }
}

public sealed class BookingExecutionResult
{
    public Guid ExecutionId { get; set; }
    public Guid BookingId { get; set; }
    public string? DocNo { get; set; }
    public decimal Quantity { get; set; }
    public decimal MeterUnits { get; set; }
    public decimal MeterValueAfter { get; set; }
    public decimal CostTotal { get; set; }
    /// <summary>سند التحصيل مع التنفيذ الفائت إن وُجد.</summary>
    public Guid? CollectionVoucherId { get; set; }
    public string? CollectionVoucherNo { get; set; }
    public decimal CollectionAmount { get; set; }
}

/// <summary>سطر جلسة منفذة لعرض حركات العميل — الهوية برقم العميل.</summary>
public sealed class CustomerExecutionMovement
{
    public Guid BranchId { get; set; }
    public string? DocNo { get; set; }
    public DateOnly ExecutionDate { get; set; }
    public string? BookingNo { get; set; }
    public string ItemCode { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string? ExecutorName { get; set; }
    public decimal Quantity { get; set; }
    public decimal MeterUnits { get; set; }
    public string Status { get; set; } = ExecutionStatuses.Draft;
    public string ExecutionType { get; set; } = ExecutionTypes.Original;
    public bool IsReversed { get; set; }
}
