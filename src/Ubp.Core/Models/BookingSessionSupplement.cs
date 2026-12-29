namespace Ubp.Core.Models;

/// <summary>
/// «ملحق جلسة» — 0374: بلصات ومبلغ إضافيان على جلسة منفذة أصلاً، يُسجَّلان
/// من «الخدمات المحجوزة» بحفظ واحد. لا كمية جديدة ولا إعادة كتابة لقيمة
/// الحجز: سطر تنفيذ ملحق بكمية صفر وإيراده وبلصاته، واستحقاق على الحجز
/// بالمبلغ، وإيصال سداد اختياري مرتبط به يقفل الاستحقاق.
/// </summary>
public sealed class BookingSessionSupplementInput
{
    public Guid BookingId { get; set; }
    public Guid LineId { get; set; }
    public Guid BranchId { get; set; }
    /// <summary>سطر التنفيذ الأصلي المختار من الجلسات المنفذة فقط.</summary>
    public Guid OriginalExecutionLineId { get; set; }
    /// <summary>البلصات الإضافية (&gt;= 0، وأكبر من صفر للصنف المرتبط بعدّاد).</summary>
    public decimal ExtraPulses { get; set; }
    /// <summary>المبلغ الإضافي المستحق على العميلة (&gt; 0).</summary>
    public decimal Amount { get; set; }
    /// <summary>سبب الملحق — إلزامي للتوثيق.</summary>
    public string Reason { get; set; } = "";
    /// <summary>خزينة السداد؛ فارغة = تسجيل دون سداد ويبقى الاستحقاق للتحصيل العادي.</summary>
    public Guid? TreasuryId { get; set; }
}

/// <summary>جلسة منفذة أصلية قابلة لاختيارها أصلاً للملحق.</summary>
public sealed class SupplementOriginalSession
{
    public Guid ExecutionId { get; set; }
    public Guid ExecutionLineId { get; set; }
    public string? DocNo { get; set; }
    public DateOnly ExecutionDate { get; set; }
    public string Status { get; set; } = "";
    public Guid? ShiftId { get; set; }
    public decimal Quantity { get; set; }
    public decimal MeterUnits { get; set; }
    public decimal TotalAmount { get; set; }
    public Guid? EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    public string? DeviceName { get; set; }
    public Guid ItemId { get; set; }
    public Guid? ItemCategoryId { get; set; }
    public bool ItemIsMetered { get; set; }
    public Guid BranchId { get; set; }
}

/// <summary>نتيجة تسجيل الملحق: تنفيذه وإيصال سداده إن وُجد.</summary>
public sealed class BookingSessionSupplementResult
{
    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public Guid LineId { get; set; }
    public Guid BranchId { get; set; }
    public Guid ExecutionId { get; set; }
    public string? ExecutionDocNo { get; set; }
    public string ExecutionStatus { get; set; } = "";
    public Guid? ShiftId { get; set; }
    public decimal Amount { get; set; }
    public decimal ExtraPulses { get; set; }
    public Guid? VoucherId { get; set; }
    public string? VoucherNo { get; set; }
    public string? VoucherStatus { get; set; }
}
