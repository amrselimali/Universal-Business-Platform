namespace Ubp.Core.Models;

/// <summary>
/// تعريف زر مصروف مخصص يعرّفه صاحب المشروع من الإعدادات (0334):
/// اسم الزر وحساب المصروف وترتيب الظهور والخلايا التي تظهر في سطر
/// التسجيل عند ضغطه في شاشة «مصروفات تشغيلية» والقيم الافتراضية.
/// </summary>
public sealed class ExpenseButtonDefinition
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = "";
    public string AccountName { get; set; } = "";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;

    // الخلايا التي تظهر في سطر التسجيل عند ضغط الزر. التاريخ وطريقة السداد
    // غير معلّمتين افتراضياً في زر جديد (0337): التاريخ يعمل بيوم التسجيل
    // وآجل/الخزينة بالافتراضي المضبوط، دون ظهور حتى يعلّمهما صاحب المشروع.
    public bool ShowDate { get; set; }
    public bool ShowDescription { get; set; } = true;
    public bool ShowAmount { get; set; } = true;
    public bool ShowTreasury { get; set; }
    // «آجل على حساب المورد» خلية مستقلة عن الخزينة (0337): تعليمها وقيمتها
    // الافتراضية واسم عرضها منفصلة، فيمكن إظهار أحدهما وإخفاء الآخر.
    public bool ShowOnCredit { get; set; }
    public bool ShowSupplier { get; set; }
    public bool ShowEmployee { get; set; }
    public bool ShowItem { get; set; }
    public bool ShowQuantity { get; set; }
    public bool ShowUnitPrice { get; set; }
    public bool ShowCostCenter { get; set; }
    public bool ShowNotes { get; set; }

    // أسماء عرض مخصصة لخلايا سطر التسجيل فقط (0336): فارغ يعني الاسم الأصلي.
    public string? LabelDate { get; set; }
    public string? LabelDescription { get; set; }
    public string? LabelAmount { get; set; }
    public string? LabelTreasury { get; set; }
    public string? LabelSupplier { get; set; }
    public string? LabelEmployee { get; set; }
    public string? LabelItem { get; set; }
    public string? LabelQuantity { get; set; }
    public string? LabelUnitPrice { get; set; }
    public string? LabelCostCenter { get; set; }
    public string? LabelNotes { get; set; }
    public string? LabelBranch { get; set; }
    public string? LabelOnCredit { get; set; }

    // قيم افتراضية تُعبَّأ في سطر التسجيل.
    public Guid? DefaultTreasuryId { get; set; }
    public string? DefaultTreasuryName { get; set; }
    public Guid? DefaultSupplierId { get; set; }
    public string? DefaultSupplierName { get; set; }
    public bool DefaultOnCredit { get; set; }
    public string? DefaultDescription { get; set; }
    public decimal? DefaultAmount { get; set; }
    public decimal? DefaultQuantity { get; set; }
    public decimal? DefaultUnitPrice { get; set; }
    public Guid? DefaultEmployeeId { get; set; }
    public string? DefaultEmployeeName { get; set; }
    public Guid? DefaultItemId { get; set; }
    public string? DefaultItemCode { get; set; }
    public string? DefaultItemName { get; set; }
    public Guid? DefaultCostCenterId { get; set; }
    public string? DefaultCostCenterName { get; set; }
    public string? DefaultNotes { get; set; }

    /// <summary>
    /// هل يحمل المستخدم الحالي صلاحية إظهار الخلايا الافتراضية غير المعلّمة
    /// (0335)؟ تُعبَّأ عند عرض الأزرار في الشاشة ولا تُحفظ في قاعدة البيانات.
    /// </summary>
    public bool CanShowDefaults { get; set; }

    public ExpenseButtonDefinition Clone() => (ExpenseButtonDefinition)MemberwiseClone();
}

/// <summary>قيم سطر تسجيل زر مصروف مخصص كما أدخلها المستخدم في الشاشة.</summary>
public sealed class CustomExpenseInput
{
    public Guid BranchId { get; set; }
    public DateTime? DocDate { get; set; }
    public string? Description { get; set; }
    public decimal? Amount { get; set; }
    public Guid? TreasuryId { get; set; }
    public bool? OnCredit { get; set; }
    public Guid? SupplierId { get; set; }
    public Guid? EmployeeId { get; set; }
    public Guid? ItemId { get; set; }
    public decimal? Quantity { get; set; }
    public decimal? UnitPrice { get; set; }
    public Guid? CostCenterId { get; set; }
    public string? Notes { get; set; }
}
