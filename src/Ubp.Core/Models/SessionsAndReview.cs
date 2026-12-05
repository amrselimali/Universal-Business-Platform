namespace Ubp.Core.Models;

/// <summary>أنواع عملية سطر الخدمة — 0084.</summary>
public static class ServiceOperationTypes
{
    public const string Normal = "normal";
    public const string Gift = "gift";
    public const string Treatment = "treatment";

    public static bool IsValid(string? value) => value is Normal or Gift or Treatment;
    public static string Normalize(string? value) =>
        IsValid(value) ? value! : Normal;
}

/// <summary>صرف سلفة لموظف من المصروفات التشغيلية على حساب مختار — 0084.</summary>
public sealed class EmployeeAdvanceInput
{
    public Guid BranchId { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid? TreasuryId { get; set; }
    public Guid? TreasuryMethodId { get; set; }
    /// <summary>الحساب الذي تُحمَّل عليه السلفة (مدين). إن كان فارغًا يُستخدم حساب سلف الموظفين الافتراضي.</summary>
    public Guid? ChargeAccountId { get; set; }
    /// <summary>
    /// مصدر الصرف من **حساب شجرة** بدل الخزينة (دائن السلفة). إن حُدِّد يُغني عن الخزينة — 0232.
    /// </summary>
    public Guid? CreditAccountId { get; set; }
    public decimal Amount { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }
    /// <summary>
    /// عدد الأقساط المطلوب في حوار الطلب (اختياري — البند 9): إن حُدِّد استُخدم
    /// عند توليد الخطة التلقائية عند الصرف بدل افتراضي الإعدادات؛ وإن تُرك
    /// فارغاً استُخدم افتراضي الإعدادات.
    /// </summary>
    public int? RequestedInstallments { get; set; }
    /// <summary>
    /// ترحيل فوري بلا تأجيل على الشفت — يُستخدم من شاشة **سلف وجزاءات الموظفين** فقط (0232).
    /// الافتراضي false: يبقى السلوك القديم (مسودة على الشفت المفتوح) كما من شاشة المصروفات.
    /// </summary>
    public bool PostImmediately { get; set; }
}

/// <summary>جزاء على موظف: يُحمَّل على **حساب جزاءات الموظفين الافتراضي** ويُقابل بحساب إيرادات الجزاءات — 0232، والمدين الافتراضي فقط منذ 0240 (البند 12.1).</summary>
public sealed class EmployeePenaltyInput
{
    public Guid BranchId { get; set; }
    public Guid EmployeeId { get; set; }
    public decimal Amount { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }
    /// <summary>حساب الإيرادات المقابل (دائن)؛ الافتراضي مفتاح employee_penalty_revenue ثم sales_revenue.</summary>
    public Guid? RevenueAccountId { get; set; }
    /// <summary>نوع الجزاء: complaint / shortage / treatment / manual — افتراضي manual.</summary>
    public string Kind { get; set; } = EmployeePenaltyKinds.Manual;
}

/// <summary>أنواع الجزاء — 0240.</summary>
public static class EmployeePenaltyKinds
{
    public const string Complaint = "complaint";
    public const string Shortage = "shortage";
    public const string Treatment = "treatment";
    public const string Manual = "manual";

    public static bool IsValid(string? value) =>
        value is Complaint or Shortage or Treatment or Manual;
    public static string Normalize(string? value) =>
        IsValid(value) ? value! : Manual;
}

/// <summary>مصدر عجز الخزينة في حوار تسوية العجز — 0240 (البند 12.3).</summary>
public static class TreasuryShortageSources
{
    /// <summary>عجز شفت معتمَد: تعيين فقط لصف جزاء على قيد الاعتماد، بلا قيد جديد.</summary>
    public const string Shift = "shift";
    /// <summary>عجز يدوي: قيد جديد + صف جزاء.</summary>
    public const string Manual = "manual";

    public static bool IsValid(string? value) => value is Shift or Manual;
    public static string Normalize(string? value) =>
        IsValid(value) ? value! : Manual;
}

/// <summary>
/// تسوية عجز خزينة: **مدين حساب جزاءات الموظفين** المربوط في إعدادات الحسابات (مع الموظف
/// المسؤول) / **دائن حساب عجز الخزينة** المربوط بالخزينة أو الافتراضي cash_over_short — 0234.
/// </summary>
public sealed class TreasuryShortageInput
{
    public Guid BranchId { get; set; }
    public Guid? TreasuryId { get; set; }
    /// <summary>الموظف المسؤول عن العجز (يُحمَّل على حساب الجزاءات باسمه).</summary>
    public Guid EmployeeId { get; set; }
    public decimal Amount { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }
    /// <summary>حساب عجز الخزينة (دائن)؛ الافتراضي المربوط بالخزينة ثم مفتاح cash_over_short.</summary>
    public Guid? ShortageAccountId { get; set; }
    /// <summary>مصدر العجز: shift (عجز شفت معتمَد — تعيين فقط) أو manual (عجز يدوي — قيد جديد)؛ افتراضي manual — 0240.</summary>
    public string Source { get; set; } = TreasuryShortageSources.Manual;
    /// <summary>صف عدّ النقدية للشفت عند مصدر shift.</summary>
    public Guid? ShiftCashCountId { get; set; }
}

/// <summary>نتيجة إنشاء حركة مالية من شاشة السلف (جزاء/عجز) — 0232.</summary>
public sealed class EmployeeChargeResult
{
    public string DocNo { get; set; } = "";
    public Guid JournalEntryId { get; set; }
    public decimal Amount { get; set; }
    public Guid DebitAccountId { get; set; }
    public Guid CreditAccountId { get; set; }
    /// <summary>معرّف صف الجزاء المنشأ في employee_penalties (0256 — لكتابة التدقيق)؛ كل المسارات الثلاثة تنشئ صفاً.</summary>
    public Guid? PenaltyId { get; set; }
}

public sealed class EmployeeAdvance
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public string? DocNo { get; set; }
    public DateTime DocDate { get; set; }
    public Guid EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    public Guid? TreasuryId { get; set; }
    public string? TreasuryName { get; set; }
    /// <summary>حساب الصرف عند اختيار «حساب من الشجرة» بدل الخزينة — 0232.</summary>
    public Guid? CreditAccountId { get; set; }
    public Guid? TreasuryMethodId { get; set; }
    public string? MethodName { get; set; }
    public Guid ChargeAccountId { get; set; }
    public string? ChargeAccountName { get; set; }
    public decimal Amount { get; set; }
    /// <summary>draft | approved | posted | rejected | cancelled — سير الاعتماد (0248).</summary>
    public string Status { get; set; } = "posted";
    public Guid? JournalEntryId { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PostedAt { get; set; }
    /// <summary>منشئ الطلب — لفصل المهام عند الاعتماد (المعتمِد ≠ المنشئ إلا سوبر أدمن).</summary>
    public Guid? CreatedBy { get; set; }
    /// <summary>المعتمِد عند الاعتماد والصرف (0248).</summary>
    public Guid? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    /// <summary>عدد الأقساط المطلوب في حوار الطلب (البند 9) — null = افتراضي الإعدادات.</summary>
    public int? RequestedInstallments { get; set; }
}

/// <summary>جزاء مسجَّل على موظف — مصدر ثانٍ للخصم من المرتب بجانب السلف (البند 5 — 0240).</summary>
public sealed class EmployeePenalty
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public string? DocNo { get; set; }
    public DateTime DocDate { get; set; }
    public Guid EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    /// <summary>complaint / shortage / treatment / manual.</summary>
    public string Kind { get; set; } = EmployeePenaltyKinds.Manual;
    /// <summary>employee_penalty / treasury_shortage / execution / manual.</summary>
    public string? SourceType { get; set; }
    /// <summary>سطر القيد المدين — مفتاح الربط مع التسويات.</summary>
    public Guid? SourceLineId { get; set; }
    public Guid? JournalEntryId { get; set; }
    /// <summary>الحساب المحمَّل: للصفوف الجديدة = الافتراضي employee_penalties دائماً.</summary>
    public Guid DebitAccountId { get; set; }
    public string? DebitAccountName { get; set; }
    public Guid? CreditAccountId { get; set; }
    public string? CreditAccountName { get; set; }
    public decimal Amount { get; set; }
    public string? Notes { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>قسط من خطة تقسيط جزاء — على نمط EmployeeAdvanceInstallment (البند 10 — 0240).</summary>
public sealed class EmployeePenaltyInstallment
{
    public Guid Id { get; set; }
    public Guid PenaltyId { get; set; }
    public int No { get; set; }
    public DateTime DueDate { get; set; }
    public decimal Amount { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal RemainingAmount => Amount - PaidAmount;
    /// <summary>open | partial | paid.</summary>
    public string Status { get; set; } = EmployeeAdvanceSettleStatuses.Open;
    /// <summary>تاريخ إحلال الخطة بخطة أحدث (بلا حذف)؛ القراءة تشترط NULL.</summary>
    public DateTimeOffset? SupersededAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>عجز شفت مفتوح بلا صف جزاء ولا تسوية — لمنتقي مصدر العجز في حوار تسوية العجز (البند 12.3).</summary>
public sealed class OpenShiftShortageRow
{
    public Guid ShiftCashCountId { get; set; }
    public string ShiftNo { get; set; } = "";
    public DateTime ShiftDate { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>تعديل يقوم به يوزر المراجعة على سطر مستند قبل/عند الترحيل — 0084.</summary>
public sealed class ReviewAdjustmentInput
{
    public Guid ShiftId { get; set; }
    public string EntityType { get; set; } = "";
    public Guid EntityId { get; set; }
    public Guid? LineId { get; set; }
    /// <summary>الحقل المعدَّل: quantity / unit_price / amount / description / note.</summary>
    public string Field { get; set; } = "";
    public string? NewValue { get; set; }
    public string? Note { get; set; }
}

public sealed class ReviewAdjustment
{
    public Guid Id { get; set; }
    public Guid ShiftId { get; set; }
    public string EntityType { get; set; } = "";
    public Guid EntityId { get; set; }
    public Guid? LineId { get; set; }
    public string Field { get; set; } = "";
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public decimal DiffAmount { get; set; }
    public decimal DiffQuantity { get; set; }
    public string? Note { get; set; }
    public string Status { get; set; } = "pending";
    public Guid? JournalEntryId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ReviewNote
{
    public Guid Id { get; set; }
    public Guid ShiftId { get; set; }
    public string EntityType { get; set; } = "";
    public Guid EntityId { get; set; }
    public string Note { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>الحقول القابلة للتعديل لكل نوع مستند (Whitelist) — 0084.</summary>
public static class ReviewAdjustmentRules
{
    public const string Quantity = "quantity";
    public const string UnitPrice = "unit_price";
    public const string Amount = "amount";
    public const string Description = "description";
    public const string Note = "note";

    private static readonly Dictionary<string, HashSet<string>> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["operating_expense"] = new(StringComparer.OrdinalIgnoreCase)
            { Quantity, UnitPrice, Amount, Description },
        ["booking"] = new(StringComparer.OrdinalIgnoreCase) { Quantity, UnitPrice },
        ["voucher"] = new(StringComparer.OrdinalIgnoreCase) { Amount, Description },
        ["commercial_document"] = new(StringComparer.OrdinalIgnoreCase) { Quantity, UnitPrice, Amount },
        ["service_transfer"] = new(StringComparer.OrdinalIgnoreCase) { Quantity },
    };

    public static bool IsEditable(string entityType, string field) =>
        Fields.TryGetValue(entityType, out var set) && set.Contains(field);
}
