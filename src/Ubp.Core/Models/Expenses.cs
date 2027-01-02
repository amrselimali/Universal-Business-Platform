namespace Ubp.Core.Models;

/// <summary>حالات مستند المصروفات التشغيلية.</summary>
public static class OperatingExpenseStatuses
{
    public const string Draft = "DRAFT";
    public const string Posted = "POSTED";
}

/// <summary>سطر مصروف: حساب من شجرة الحسابات + بيان/كمية/سعر، ويجوز أن يكون بندًا مخزنيًا.</summary>
public sealed class OperatingExpenseLineInput
{
    public Guid AccountId { get; set; }
    public Guid? ItemId { get; set; }
    public Guid? UnitId { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? CostCenterId { get; set; }
    public string? Description { get; set; }
    public decimal Quantity { get; set; } = 1;
    public decimal UnitPrice { get; set; }

    /// <summary>القيمة = الكمية × سعر الوحدة (تُحسب على السيرفر).</summary>
    public decimal Amount => Math.Round(Quantity * UnitPrice, 2, MidpointRounding.AwayFromZero);
}

public sealed class OperatingExpenseInput
{
    public Guid BranchId { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public Guid SupplierId { get; set; }
    public Guid? TreasuryId { get; set; }
    /// <summary>اختياري: تُستخدم طريقة الخزينة الافتراضية تلقائياً — 0093.</summary>
    public Guid? TreasuryMethodId { get; set; }
    public string? Notes { get; set; }
    /// <summary>الموظف المختار في سطر تسجيل زر مصروف مخصص إن وُجد (0334).</summary>
    public Guid? EmployeeId { get; set; }
    /// <summary>زر المصروف المخصص الذي أنشأ المستند إن وُجد (0334).</summary>
    public Guid? CustomButtonId { get; set; }
    /// <summary>عملية فائتة: الشفت المغلق تحت المراجعة المستهدف صراحةً (0380).</summary>
    public Guid? MissedShiftId { get; set; }
    /// <summary>سبب الإضافة الفائتة الإلزامي، يوثق في سجل الأنشطة (0380).</summary>
    public string? MissedReason { get; set; }
    public List<OperatingExpenseLineInput> Lines { get; set; } = new();
}

public sealed class OperatingExpenseLine
{
    public Guid Id { get; set; }
    public int LineNo { get; set; }
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = "";
    public string AccountName { get; set; } = "";
    public Guid? ItemId { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemName { get; set; }
    public Guid? UnitId { get; set; }
    public Guid? WarehouseId { get; set; }
    public string? WarehouseName { get; set; }
    public Guid? CostCenterId { get; set; }
    public string? CostCenterName { get; set; }
    public string? Description { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Amount { get; set; }
    public Guid? StockDocumentId { get; set; }

    public bool IsStockLine => ItemId is not null;
}

public sealed class OperatingExpense
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public string? DocNo { get; set; }
    public DateTime DocDate { get; set; }
    public Guid SupplierId { get; set; }
    public string SupplierName { get; set; } = "";
    public Guid? TreasuryId { get; set; }
    public string? TreasuryName { get; set; }
    public Guid? TreasuryMethodId { get; set; }
    public string? MethodName { get; set; }
    public Guid? EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    public Guid? CustomButtonId { get; set; }
    public string? CustomButtonName { get; set; }
    /// <summary>سلفة الموظف المرتبطة بمصروف زر «يخصم من موظف» (0368).</summary>
    public Guid? EmployeeAdvanceId { get; set; }
    /// <summary>الشفت المستهدف إن كان المصروف عملية فائتة (0380).</summary>
    public Guid? ShiftId { get; set; }
    /// <summary>بيان سطور المصروف مجمعاً لعرضه مع الملاحظات.</summary>
    public string? Description { get; set; }
    public string? Notes { get; set; }
    public decimal TotalAmount { get; set; }
    public string Status { get; set; } = OperatingExpenseStatuses.Draft;
    public Guid? JournalEntryId { get; set; }
    public Guid? StockDocumentId { get; set; }
    public Guid? VoucherId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PostedAt { get; set; }
    public IReadOnlyList<OperatingExpenseLine> Lines { get; set; } =
        Array.Empty<OperatingExpenseLine>();

    public bool IsDraft => Status == OperatingExpenseStatuses.Draft;
    /// <summary>مسدد من الشاشة (خزينة) أو آجل على حساب المورد.</summary>
    public bool IsPaid => TreasuryId is not null;
    /// <summary>المسدد لاحقاً من سدادات المصروف الآجل (0340).</summary>
    public decimal PaidAmount { get; set; }
    /// <summary>المستحق من مصروف آجل بعد سداداته اللاحقة، مسودة كان أو مرحّلاً.</summary>
    public decimal DueAmount => TreasuryId is null
        ? Math.Max(0, Math.Round(TotalAmount - PaidAmount, 2,
            MidpointRounding.AwayFromZero))
        : 0;
}

/// <summary>صف جدول مصروفات التشغيل الموحّد: مصروف أو مرتجع مشتريات.</summary>
public sealed record OperatingExpenseListRow(
    OperatingExpense? Expense, PurchaseReturn? Return);

/// <summary>مصروف آجل غير مسدد للاختيار في سطر سداد المصروفات الآجلة.</summary>
public sealed class DeferredExpenseOption
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public string? DocNo { get; set; }
    /// <summary>حالة المستند: مسودة بلا رقم بعد أو مرحّل، وكلاهما قابل للسداد.</summary>
    public string Status { get; set; } = OperatingExpenseStatuses.Posted;
    public bool IsDraft => Status == OperatingExpenseStatuses.Draft;
    public DateTime DocDate { get; set; }
    public Guid SupplierId { get; set; }
    public string SupplierName { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>أصناف سطور المصروف المسجلة مع الاستلام.</summary>
    public string? ItemName { get; set; }
    /// <summary>إجمالي كميات سطور المصروف المسجلة مع الاستلام.</summary>
    public decimal Quantity { get; set; }
    /// <summary>ملاحظات رأس المستند المسجلة مع الاستلام.</summary>
    public string? ReceiptNotes { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal DueAmount { get; set; }
    public IReadOnlyList<OperatingExpensePayment> Payments { get; set; } =
        Array.Empty<OperatingExpensePayment>();
}

public sealed class OperatingExpensePaymentInput
{
    public Guid ExpenseId { get; set; }
    public Guid TreasuryId { get; set; }
    public Guid? TreasuryMethodId { get; set; }
    public decimal Amount { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }
    /// <summary>عملية فائتة: الشفت المغلق تحت المراجعة المستهدف صراحةً (0380).</summary>
    public Guid? MissedShiftId { get; set; }
    /// <summary>سبب الإضافة الفائتة الإلزامي، يوثق في سجل الأنشطة (0380).</summary>
    public string? MissedReason { get; set; }
}

/// <summary>سجل سداد مصروف آجل مرتبط بسند صرفه وقيده (0340).</summary>
public sealed class OperatingExpensePayment
{
    public Guid Id { get; set; }
    public Guid ExpenseId { get; set; }
    public Guid BranchId { get; set; }
    public Guid SupplierId { get; set; }
    public Guid TreasuryId { get; set; }
    public string? TreasuryName { get; set; }
    public Guid? TreasuryMethodId { get; set; }
    public Guid VoucherId { get; set; }
    public string? VoucherNo { get; set; }
    public Guid? JournalEntryId { get; set; }
    public Guid? ShiftId { get; set; }
    public decimal Amount { get; set; }
    public DateTime DocDate { get; set; }
    public string? Notes { get; set; }
    public string Status { get; set; } = "posted";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// زر «يخصم من موظف»: مصروف (علاجي خارجي) مربوط بسلفة بنفس المبلغ على
/// الموظف مصدرها حساب المصروف نفسه، فتظهر في السلف والقروض وتخصم من
/// مرتبه، ويظهر المصروف في مصروفات الشفت مرة واحدة (0368). بخزينة
/// مختارة يُصرف منها فوراً وقت التسجيل كباقي المصروفات المسددة، وبلا
/// خزينة يبقى آجلاً على المورد بلا أثر في أرصدة الخزائن.
/// </summary>
public sealed class EmployeeDeductionExpenseInput
{
    public Guid BranchId { get; set; }
    public Guid SupplierId { get; set; }
    public Guid EmployeeId { get; set; }
    /// <summary>اختيارية: خزينة الصرف الفوري، وفراغها = آجل على المورد.</summary>
    public Guid? TreasuryId { get; set; }
    public Guid AccountId { get; set; }
    public decimal Amount { get; set; }
    public string? Notes { get; set; }
}
