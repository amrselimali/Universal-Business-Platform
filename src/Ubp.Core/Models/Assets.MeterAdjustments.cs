namespace Ubp.Core.Models;

public static class MeterStatementModes
{
    public const string Month = "month";
    public const string Day = "day";
    public const string SingleDay = "single";

    public static bool IsValid(string? value) => value is Month or Day or SingleDay;
}

/// <summary>أنواع تسويات العدّاد: يدوية من شاشة العدادات، أو فرق شفت من تقرير الشفت — 0231.</summary>
public static class MeterAdjustmentSources
{
    public const string Manual = "MANUAL";
    public const string Shift = "SHIFT";
}

/// <summary>سطر توزيع فرق عدّاد الشفت على موظف — 0233.</summary>
public sealed class ShiftMeterAllocation
{
    /// <summary>طريقة التسوية: EMPLOYEE على موظف أو MAINTENANCE صيانة الجهاز — 0309.</summary>
    public string ChargeType { get; set; } = MeterAdjustmentChargeTypes.Employee;
    /// <summary>الموظف عند التحميل على موظف؛ فارغ في صيانة الجهاز.</summary>
    public Guid? EmployeeId { get; set; }
    public decimal Units { get; set; }
}

/// <summary>
/// توزيع فرق عدّاد جهاز في شفت على أكثر من موظف: الجهاز/الفرع/سعر الوحدة تلقائي، والمدخل
/// هو **الموظف وعدد الوحدات** فقط، بشرط ألا يتجاوز مجموع الوحدات فرق العدّاد — 0233.
/// </summary>
public sealed class ShiftMeterAllocationInput
{
    public Guid ShiftId { get; set; }
    public Guid AssetId { get; set; }
    /// <summary>سعر الوحدة الافتراضي من ملف الأصل (غير معروض للمستخدم).</summary>
    public decimal UnitPrice { get; set; }
    public DateTime AdjustedAt { get; set; } = DateTime.Today;
    /// <summary>فرق العدّاد في الشفت (حد أعلى لمجموع الوحدات).</summary>
    public decimal Difference { get; set; }
    public string? Note { get; set; }
    public List<ShiftMeterAllocation> Allocations { get; set; } = new();
}

/// <summary>أنواع تحميل فرق تسوية العدّاد — 0230.</summary>
public static class MeterAdjustmentChargeTypes
{
    public const string None = "NONE";
    public const string Employee = "EMPLOYEE";
    public const string Account = "ACCOUNT";
    /// <summary>صيانة الجهاز: تُرحَّل افتراضيًا على حساب إيرادات تسويات عدادات الأجهزة — 0309.</summary>
    public const string Maintenance = "MAINTENANCE";

    public static bool IsValid(string? value) =>
        value is None or Employee or Account or Maintenance;
}

/// <summary>تسوية عدّاد: وحدات موجبة أو سالبة مع ملاحظة وتاريخ (يُسجَّل في سجل عدادات الجهاز).</summary>
public sealed class AssetMeterAdjustmentInput
{
    public Guid AssetId { get; set; }
    public DateTime AdjustedAt { get; set; } = DateTime.Today;
    public decimal Units { get; set; }
    public string? Note { get; set; }

    /// <summary>تحميل الفرق: NONE / EMPLOYEE / ACCOUNT — 0230.</summary>
    public string ChargeType { get; set; } = MeterAdjustmentChargeTypes.None;
    public Guid? EmployeeId { get; set; }
    public Guid? AccountId { get; set; }
    /// <summary>سعر الوحدة (الإجمالي = |الوحدات| × السعر).</summary>
    public decimal UnitPrice { get; set; }
    /// <summary>الشفت المرتبط (تسوية فرق شفت من تقرير الشفت) — 0231.</summary>
    public Guid? ShiftId { get; set; }
    /// <summary>MANUAL من شاشة العدادات أو SHIFT من تقرير الشفت — 0231.</summary>
    public string Source { get; set; } = MeterAdjustmentSources.Manual;
    public decimal TotalAmount => Math.Round(Math.Abs(Units) * UnitPrice, 2,
        MidpointRounding.AwayFromZero);
}

public sealed class AssetMeterAdjustment
{
    public Guid Id { get; set; }
    public Guid AssetId { get; set; }
    public DateTimeOffset AdjustedAt { get; set; }
    public decimal Units { get; set; }
    public string? Note { get; set; }
    public string ChargeType { get; set; } = MeterAdjustmentChargeTypes.None;
    public Guid? EmployeeId { get; set; }
    /// <summary>اسم الموظف للعرض، مقنّعاً لموظف الإدارة العليا بلا صلاحية (0326).</summary>
    public string? EmployeeName { get; set; }
    public Guid? AccountId { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal TotalAmount { get; set; }
    public Guid? JournalEntryId { get; set; }
    /// <summary>حالة قيد التسوية: posted فورًا، أو draft معلّق على الشفت يُرحَّل باعتماد المراجعة — 0230.</summary>
    public string EntryStatus { get; set; } = "posted";
    /// <summary>الشفت المرتبط (تسوية فرق شفت) — 0231.</summary>
    public Guid? ShiftId { get; set; }
    public string Source { get; set; } = MeterAdjustmentSources.Manual;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>سطر إجمالي لفترة (شهر/يوم): بداية المدة + المستهلك + التسويات + الرصيد.</summary>
public sealed class AssetMeterStatementRow
{
    public string Period { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public decimal Opening { get; set; }
    public decimal Consumed { get; set; }
    public decimal Adjustments { get; set; }
    public decimal Closing => Opening + Consumed + Adjustments;
    /// <summary>
    /// آخر قراءة فعلية (يدوية) داخل الفترة — بلا أي حساب — وافتراضيها صفر إن لم تُسجَّل قراءة.
    /// </summary>
    public decimal ActualReading { get; set; }
    /// <summary>الفرق = القراءة الفعلية − الرصيد المحسوب (سالب = رصيد أقل من القراءة).</summary>
    public decimal Difference =>
        Math.Round(ActualReading - Closing, 2, MidpointRounding.AwayFromZero);
    public string? AdjustmentNotes { get; set; }
}

/// <summary>
/// استهلاك عدّاد من تنفيذ **مسودة** لم يُرحَّل بعد (لا يوجد له قراءة عدّاد حتى اعتماد المراجعة)،
/// يُحسب في كشف متابعة العدّاد مع المرحّل — 0221.
/// </summary>
public sealed class AssetMeterDraftUsage
{
    public DateTimeOffset At { get; set; }
    public decimal Units { get; set; }
    public string? DocNo { get; set; }
    public string? ItemName { get; set; }
    /// <summary>DRAFT لتنفيذ عميل، EMPLOYEE_SESSION لجلسة موظف (0330).</summary>
    public string Source { get; set; } = "DRAFT";
    public string? EmployeeName { get; set; }
    public string? ShiftCode { get; set; }
}

/// <summary>حركة تفصيلية داخل الفترة: قراءة عدّاد أو تسوية.</summary>
public sealed class AssetMeterMovement
{
    public string Kind { get; set; } = "READING";
    public DateTimeOffset At { get; set; }
    public decimal Value { get; set; }
    public decimal Units { get; set; }
    public string? Source { get; set; }
    public string? Note { get; set; }

    public bool IsAdjustment => Kind == "ADJUSTMENT";
    /// <summary>استهلاك تنفيذ مسودة لم يُرحَّل بعد — 0221.</summary>
    public bool IsDraft => Kind == "DRAFT";
}

/// <summary>كشف متابعة العدّاد: بيانات الأصل + سطور الفترات + الحركات التفصيلية.</summary>
public sealed class AssetMeterStatement
{
    public Guid AssetId { get; set; }
    public string AssetCode { get; set; } = "";
    public string AssetName { get; set; } = "";
    public string? BranchName { get; set; }
    /// <summary>فرع الأصل — لتصفية الموظفين في تسوية العدّاد (0230).</summary>
    public Guid? BranchId { get; set; }
    /// <summary>سعر وحدة العدّاد الافتراضي من ملف الأصل — 0231.</summary>
    public decimal MeterUnitPrice { get; set; }
    public string? MeterType { get; set; }
    public decimal CurrentValue { get; set; }
    public string Mode { get; set; } = MeterStatementModes.Month;
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public IReadOnlyList<AssetMeterStatementRow> Rows { get; set; } =
        Array.Empty<AssetMeterStatementRow>();
    public IReadOnlyList<AssetMeterMovement> Movements { get; set; } =
        Array.Empty<AssetMeterMovement>();
}
