namespace Ubp.Core.Models;

/// <summary>طرق تسوية سلفة الموظف — 0226.</summary>
public static class EmployeeAdvanceSettlementMethods
{
    /// <summary>تحصيل نقدي من الخزينة.</summary>
    public const string Cash = "cash";
    /// <summary>تسوية على حساب محدد (خصم/مقاصة).</summary>
    public const string Account = "account";
    /// <summary>خصم ضمن المرتب (يُربط بتشغيل المرتب).</summary>
    public const string Payroll = "payroll";

    public static readonly string[] All = { Cash, Account, Payroll };

    public static string LabelKey(string method) => method switch
    {
        Cash => "payroll.loans.method_cash",
        Account => "payroll.loans.method_account",
        Payroll => "payroll.loans.method_payroll",
        _ => "payroll.loans.method_cash"
    };
}

/// <summary>حالات تسوية السلفة المعروضة في فلتر الشاشة — 0226.</summary>
public static class EmployeeAdvanceSettleStatuses
{
    public const string All = "all";
    public const string Open = "open";
    public const string Partial = "partial";
    public const string Settled = "settled";
}

/// <summary>نوع التسجيل الملتقط من الحسابات المربوطة — 0226.</summary>
public static class EmployeeAdvancePostingKinds
{
    /// <summary>تسجيل على حساب تحميل الجلسة العلاجية الخاص بالموظف.</summary>
    public const string TreatmentAccount = "treatment_account";
    /// <summary>تسجيل على حساب سلف الموظفين العام (إدارة الحسابات).</summary>
    public const string AdvancesAccount = "advances_account";
}

/// <summary>فلاتر شاشة سلف وقروض الموظفين — 0226.</summary>
public sealed class EmployeeAdvanceFilter
{
    public Guid? BranchId { get; set; }
    public Guid? EmployeeId { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    /// <summary>all | open | partial | settled.</summary>
    public string Status { get; set; } = EmployeeAdvanceSettleStatuses.All;
    public int Limit { get; set; } = 500;
}

/// <summary>سطر سلفة في شاشة سلف وقروض الموظفين مع المسدد والمتبقي — 0226.</summary>
public sealed class EmployeeAdvanceRow
{
    public Guid Id { get; set; }
    public string? DocNo { get; set; }
    public DateTime DocDate { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public Guid EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    public string? EmployeeCode { get; set; }
    public Guid ChargeAccountId { get; set; }
    public string? ChargeAccountName { get; set; }
    public decimal Amount { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal RemainingAmount { get; set; }
    public int InstallmentsCount { get; set; }
    public int PaidInstallments { get; set; }
    /// <summary>open | partial | settled.</summary>
    public string SettleStatus { get; set; } = EmployeeAdvanceSettleStatuses.Open;
    public string? Status { get; set; }
    public string? Notes { get; set; }
    public Guid? JournalEntryId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>حركة تسوية على سلفة/تسجيل موظف — 0226.</summary>
public sealed class EmployeeAdvanceMovement
{
    public Guid Id { get; set; }
    public string? DocNo { get; set; }
    public DateTime SettleDate { get; set; }
    public decimal Amount { get; set; }
    public string Method { get; set; } = EmployeeAdvanceSettlementMethods.Cash;
    public string? TreasuryName { get; set; }
    public string? OffsetAccountName { get; set; }
    public string? CreditAccountName { get; set; }
    public string? EmployeeName { get; set; }
    public Guid? AdvanceId { get; set; }
    public Guid? SourceLineId { get; set; }
    public Guid? JournalEntryId { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>قسط من خطة تقسيط سلفة — 0226.</summary>
public sealed class EmployeeAdvanceInstallment
{
    public Guid Id { get; set; }
    public Guid AdvanceId { get; set; }
    public int No { get; set; }
    public DateTime DueDate { get; set; }
    public decimal Amount { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal RemainingAmount => Amount - PaidAmount;
    /// <summary>open | partial | paid.</summary>
    public string Status { get; set; } = EmployeeAdvanceSettleStatuses.Open;
}

/// <summary>
/// تسجيل محاسبي جديد التُقط تلقائيًا من الحسابات المربوطة بالموظفين
/// (حساب تحميل الجلسة العلاجية لكل موظف أو حساب سلف الموظفين العام) — 0226.
/// </summary>
public sealed class EmployeeAdvancePosting
{
    public Guid LineId { get; set; }
    public Guid EntryId { get; set; }
    public string? EntryNo { get; set; }
    public DateTime EntryDate { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public Guid AccountId { get; set; }
    public string? AccountName { get; set; }
    public string? Description { get; set; }
    public string? Reference { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal NetAmount => Debit - Credit;
    public Guid? EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    /// <summary>treatment_account | advances_account.</summary>
    public string Kind { get; set; } = EmployeeAdvancePostingKinds.TreatmentAccount;
    public string? SourceType { get; set; }
    public decimal SettledAmount { get; set; }
}

/// <summary>طلب تسوية سلفة أو تسجيل موظف (نقدًا/على حساب/ضمن المرتب) — 0226.</summary>
public sealed class EmployeeAdvanceSettlementInput
{
    /// <summary>سلفة محددة (اختياري إذا كانت التسوية على تسجيل محاسبي).</summary>
    public Guid? AdvanceId { get; set; }
    /// <summary>سطر القيد الملتقط من الحسابات المربوطة (اختياري).</summary>
    public Guid? SourceLineId { get; set; }
    /// <summary>قسط محدد من خطة التقسيط (اختياري).</summary>
    public Guid? InstallmentId { get; set; }
    public Guid? EmployeeId { get; set; }
    public DateTime SettleDate { get; set; } = DateTime.Today;
    public decimal Amount { get; set; }
    /// <summary>cash | account | payroll.</summary>
    public string Method { get; set; } = EmployeeAdvanceSettlementMethods.Cash;
    public Guid? TreasuryId { get; set; }
    /// <summary>الحساب المقابل (المدين): مطلوب لطريقة account، واختياري للمرتب (افتراضي: خصومات المرتب).</summary>
    public Guid? OffsetAccountId { get; set; }
    /// <summary>تشغيل المرتب الذي تم الخصم فيه (طريقة payroll).</summary>
    public Guid? PayrollRunId { get; set; }
    public string? Notes { get; set; }
}

/// <summary>نتيجة تسوية سلفة: رقم المستند + المتبقي — 0226.</summary>
public sealed class EmployeeAdvanceSettlement
{
    public Guid Id { get; set; }
    public string? DocNo { get; set; }
    public Guid BranchId { get; set; }
    public Guid? EmployeeId { get; set; }
    public Guid? AdvanceId { get; set; }
    public Guid? SourceLineId { get; set; }
    public DateTime SettleDate { get; set; }
    public decimal Amount { get; set; }
    public string Method { get; set; } = EmployeeAdvanceSettlementMethods.Cash;
    public decimal RemainingAmount { get; set; }
    public Guid? JournalEntryId { get; set; }
}

/// <summary>طلب إنشاء خطة تقسيط لسلفة — 0226.</summary>
public sealed class EmployeeAdvancePlanInput
{
    public Guid AdvanceId { get; set; }
    public int Count { get; set; } = 1;
    public DateTime FirstDueDate { get; set; } = DateTime.Today;
    /// <summary>كل كم شهر قسط (1 = شهري).</summary>
    public int EveryMonths { get; set; } = 1;
    /// <summary>إجمالي المقسَّم (افتراضيًا المتبقي من السلفة).</summary>
    public decimal? TotalAmount { get; set; }
}
