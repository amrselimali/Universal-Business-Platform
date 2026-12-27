namespace Ubp.Core.Models;

/// <summary>ط·ط±ظ‚ طھط³ظˆظٹط© ط³ظ„ظپط© ط§ظ„ظ…ظˆط¸ظپ â€” 0226.</summary>
public static class EmployeeAdvanceSettlementMethods
{
    /// <summary>طھط­طµظٹظ„ ظ†ظ‚ط¯ظٹ ظ…ظ† ط§ظ„ط®ط²ظٹظ†ط©.</summary>
    public const string Cash = "cash";
    /// <summary>طھط³ظˆظٹط© ط¹ظ„ظ‰ ط­ط³ط§ط¨ ظ…ط­ط¯ط¯ (ط®طµظ…/ظ…ظ‚ط§طµط©).</summary>
    public const string Account = "account";
    /// <summary>ط®طµظ… ط¶ظ…ظ† ط§ظ„ظ…ط±طھط¨ (ظٹظڈط±ط¨ط· ط¨طھط´ط؛ظٹظ„ ط§ظ„ظ…ط±طھط¨).</summary>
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

/// <summary>ط­ط§ظ„ط§طھ طھط³ظˆظٹط© ط§ظ„ط³ظ„ظپط© ط§ظ„ظ…ط¹ط±ظˆط¶ط© ظپظٹ ظپظ„طھط± ط§ظ„ط´ط§ط´ط© â€” 0226.</summary>
public static class EmployeeAdvanceSettleStatuses
{
    public const string All = "all";
    public const string Open = "open";
    public const string Partial = "partial";
    public const string Settled = "settled";
}

/// <summary>ظ†ظˆط¹ ط§ظ„طھط³ط¬ظٹظ„ ط§ظ„ظ…ظ„طھظ‚ط· ظ…ظ† ط§ظ„ط­ط³ط§ط¨ط§طھ ط§ظ„ظ…ط±ط¨ظˆط·ط© â€” 0226.</summary>
public static class EmployeeAdvancePostingKinds
{
    /// <summary>طھط³ط¬ظٹظ„ ط¹ظ„ظ‰ ط­ط³ط§ط¨ طھط­ظ…ظٹظ„ ط§ظ„ط¬ظ„ط³ط© ط§ظ„ط¹ظ„ط§ط¬ظٹط© ط§ظ„ط®ط§طµ ط¨ط§ظ„ظ…ظˆط¸ظپ.</summary>
    public const string TreatmentAccount = "treatment_account";
    /// <summary>طھط³ط¬ظٹظ„ ط¹ظ„ظ‰ ط­ط³ط§ط¨ ط¹ظ„ط§ط¬ظٹ **ظ…ط´طھط±ظƒ** ط¨ظٹظ† ط£ظƒط«ط± ظ…ظ† ظ…ظˆط¸ظپ: ظٹظ„ط²ظ… طھط­ط¯ظٹط¯ ط§ظ„ظ…ظˆط¸ظپ ط¹ظ†ط¯ ط§ظ„طھط³ظˆظٹط©.</summary>
    public const string TreatmentAccountShared = "treatment_account_shared";
    /// <summary>طھط³ط¬ظٹظ„ ط¹ظ„ظ‰ ط­ط³ط§ط¨ ط³ظ„ظپ ط§ظ„ظ…ظˆط¸ظپظٹظ† ط§ظ„ط¹ط§ظ… (ط¥ط¯ط§ط±ط© ط§ظ„ط­ط³ط§ط¨ط§طھ).</summary>
    public const string AdvancesAccount = "advances_account";
    /// <summary>حساب جزاءات الموظفين المربوط في إعدادات الحسابات — 0234.</summary>
    public const string PenaltyAccount = "penalty";
    /// <summary>حساب عجز الخزينة الذي يُرحَّل عليه عجز الشفت — 0235.</summary>
    public const string ShortageAccount = "shortage";
}

/// <summary>ظپظ„ط§طھط± ط´ط§ط´ط© ط³ظ„ظپ ظˆظ‚ط±ظˆط¶ ط§ظ„ظ…ظˆط¸ظپظٹظ† â€” 0226.</summary>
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

/// <summary>ط³ط·ط± ط³ظ„ظپط© ظپظٹ ط´ط§ط´ط© ط³ظ„ظپ ظˆظ‚ط±ظˆط¶ ط§ظ„ظ…ظˆط¸ظپظٹظ† ظ…ط¹ ط§ظ„ظ…ط³ط¯ط¯ ظˆط§ظ„ظ…طھط¨ظ‚ظٹ â€” 0226.</summary>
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
    /// <summary>منشئ الطلب — يظهر زر «إلغاء الطلب» للمنشئ فقط (البند 8).</summary>
    public Guid? CreatedBy { get; set; }
}

/// <summary>ط­ط±ظƒط© طھط³ظˆظٹط© ط¹ظ„ظ‰ ط³ظ„ظپط©/طھط³ط¬ظٹظ„ ظ…ظˆط¸ظپ â€” 0226.</summary>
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
    /// <summary>دورة المرتبات المرتبطة بتسوية «ضمن المرتب» وحالتها — لزر إلغاء تسوية المرتب.</summary>
    public Guid? PayrollRunId { get; set; }
    public string? PayrollRunStatus { get; set; }
    public Guid? InstallmentId { get; set; }
}

/// <summary>ظ‚ط³ط· ظ…ظ† ط®ط·ط© طھظ‚ط³ظٹط· ط³ظ„ظپط© â€” 0226.</summary>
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
/// طھط³ط¬ظٹظ„ ظ…ط­ط§ط³ط¨ظٹ ط¬ط¯ظٹط¯ ط§ظ„طھظڈظ‚ط· طھظ„ظ‚ط§ط¦ظٹظ‹ط§ ظ…ظ† ط§ظ„ط­ط³ط§ط¨ط§طھ ط§ظ„ظ…ط±ط¨ظˆط·ط© ط¨ط§ظ„ظ…ظˆط¸ظپظٹظ†
/// (ط­ط³ط§ط¨ طھط­ظ…ظٹظ„ ط§ظ„ط¬ظ„ط³ط© ط§ظ„ط¹ظ„ط§ط¬ظٹط© ظ„ظƒظ„ ظ…ظˆط¸ظپ ط£ظˆ ط­ط³ط§ط¨ ط³ظ„ظپ ط§ظ„ظ…ظˆط¸ظپظٹظ† ط§ظ„ط¹ط§ظ…) â€” 0226.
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
    /// <summary>تسوية «ضمن المرتب» مرتبطة بدورة مرتبات وقيدها لم يُرحَّل بعد — 0235.</summary>
    public bool PendingPayroll { get; set; }
    /// <summary>أقدم تسوية «ضمن المرتب» على السطر قابلة للإلغاء: دورتها غير
    /// مرحّلة وبلا قيد مرتبط — لزر «إلغاء تسوية المرتب» على السطر نفسه.</summary>
    public Guid? PendingPayrollSettlementId { get; set; }
}

/// <summary>ط·ظ„ط¨ طھط³ظˆظٹط© ط³ظ„ظپط© ط£ظˆ طھط³ط¬ظٹظ„ ظ…ظˆط¸ظپ (ظ†ظ‚ط¯ظ‹ط§/ط¹ظ„ظ‰ ط­ط³ط§ط¨/ط¶ظ…ظ† ط§ظ„ظ…ط±طھط¨) â€” 0226.</summary>
public sealed class EmployeeAdvanceSettlementInput
{
    /// <summary>ط³ظ„ظپط© ظ…ط­ط¯ط¯ط© (ط§ط®طھظٹط§ط±ظٹ ط¥ط°ط§ ظƒط§ظ†طھ ط§ظ„طھط³ظˆظٹط© ط¹ظ„ظ‰ طھط³ط¬ظٹظ„ ظ…ط­ط§ط³ط¨ظٹ).</summary>
    public Guid? AdvanceId { get; set; }
    /// <summary>ط³ط·ط± ط§ظ„ظ‚ظٹط¯ ط§ظ„ظ…ظ„طھظ‚ط· ظ…ظ† ط§ظ„ط­ط³ط§ط¨ط§طھ ط§ظ„ظ…ط±ط¨ظˆط·ط© (ط§ط®طھظٹط§ط±ظٹ).</summary>
    public Guid? SourceLineId { get; set; }
    /// <summary>ظ‚ط³ط· ظ…ط­ط¯ط¯ ظ…ظ† ط®ط·ط© ط§ظ„طھظ‚ط³ظٹط· (ط§ط®طھظٹط§ط±ظٹ).</summary>
    public Guid? InstallmentId { get; set; }
    public Guid? EmployeeId { get; set; }
    public DateTime SettleDate { get; set; } = DateTime.Today;
    public decimal Amount { get; set; }
    /// <summary>cash | account | payroll.</summary>
    public string Method { get; set; } = EmployeeAdvanceSettlementMethods.Cash;
    public Guid? TreasuryId { get; set; }
    /// <summary>ط§ظ„ط­ط³ط§ط¨ ط§ظ„ظ…ظ‚ط§ط¨ظ„ (ط§ظ„ظ…ط¯ظٹظ†): ظ…ط·ظ„ظˆط¨ ظ„ط·ط±ظٹظ‚ط© accountطŒ ظˆط§ط®طھظٹط§ط±ظٹ ظ„ظ„ظ…ط±طھط¨ (ط§ظپطھط±ط§ط¶ظٹ: ط®طµظˆظ…ط§طھ ط§ظ„ظ…ط±طھط¨).</summary>
    public Guid? OffsetAccountId { get; set; }
    /// <summary>طھط´ط؛ظٹظ„ ط§ظ„ظ…ط±طھط¨ ط§ظ„ط°ظٹ طھظ… ط§ظ„ط®طµظ… ظپظٹظ‡ (ط·ط±ظٹظ‚ط© payroll).</summary>
    public Guid? PayrollRunId { get; set; }
    /// <summary>بند المرتب المربوط بالتسوية «ضمن المرتب» (طبيعته تحدد اتجاه القيد) — 0236.</summary>
    public Guid? PayrollItemId { get; set; }

    public string? Notes { get; set; }
}

/// <summary>ظ†طھظٹط¬ط© طھط³ظˆظٹط© ط³ظ„ظپط©: ط±ظ‚ظ… ط§ظ„ظ…ط³طھظ†ط¯ + ط§ظ„ظ…طھط¨ظ‚ظٹ â€” 0226.</summary>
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

/// <summary>ط·ظ„ط¨ ط¥ظ†ط´ط§ط، ط®ط·ط© طھظ‚ط³ظٹط· ظ„ط³ظ„ظپط© â€” 0226.</summary>
public sealed class EmployeeAdvancePlanInput
{
    public Guid AdvanceId { get; set; }
    public int Count { get; set; } = 1;
    public DateTime FirstDueDate { get; set; } = DateTime.Today;
    /// <summary>ظƒظ„ ظƒظ… ط´ظ‡ط± ظ‚ط³ط· (1 = ط´ظ‡ط±ظٹ).</summary>
    public int EveryMonths { get; set; } = 1;
    /// <summary>ط¥ط¬ظ…ط§ظ„ظٹ ط§ظ„ظ…ظ‚ط³ظژظ‘ظ… (ط§ظپطھط±ط§ط¶ظٹظ‹ط§ ط§ظ„ظ…طھط¨ظ‚ظٹ ظ…ظ† ط§ظ„ط³ظ„ظپط©).</summary>
    public decimal? TotalAmount { get; set; }
}

/// <summary>
/// ط­ط³ط§ط¨ ظ…ط±ط¨ظˆط· ط¥ط¶ط§ظپظٹ ط¨ط§ظ„ط´ط§ط´ط© (ط³ظ„ظپ/ط¹ظ„ط§ط¬) ظ…ط¹ ظ…ظˆط¸ظپ طµط§ط­ط¨ ط§ظ„ط­ط³ط§ط¨ â€” 0227.
/// ط§ظ„ط±ط¨ط· ط§ظ„ظٹط¯ظˆظٹ ط£ط¹ظ„ظ‰ ط£ظˆظ„ظˆظٹط© ظ…ظ† ط­ط³ط§ط¨ ظ…ظ„ظپ ط§ظ„ظ…ظˆط¸ظپطŒ ظˆظٹط³ظ…ط­ ط¨ط±ط¨ط· ط£ظٹ ط¹ط¯ط¯ ظ…ظ† ط§ظ„ط­ط³ط§ط¨ط§طھ.
/// </summary>
public sealed class EmployeeAdvanceLinkedAccount
{
    public Guid Id { get; set; }
    public Guid AccountId { get; set; }
    public string? AccountCode { get; set; }
    public string? AccountName { get; set; }
    public Guid? EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    /// <summary>advance | treatment</summary>
    public string Kind { get; set; } = "advance";
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>حساب تلقائي (سلف/جزاءات/علاج من الإعدادات أو ملف الموظف) لا يُحذف من الشاشة — 0234.</summary>
    public bool IsAutomatic { get; set; }
    /// <summary>ط¹ط¯ط¯ ط§ظ„ط­ط±ظƒط§طھ ط§ظ„ظ…ط±ط­ظ‘ظ„ط© ط؛ظٹط± ط§ظ„ظ…ط³ظˆظ‘ط§ط© ط¹ظ„ظ‰ ط§ظ„ط­ط³ط§ط¨ (ظ„ظ„ط¹ط±ط¶).</summary>
    public int OpenPostings { get; set; }
}

/// <summary>ط·ظ„ط¨ ط±ط¨ط· ط­ط³ط§ط¨ ط¨ط§ظ„ط´ط§ط´ط© (ط§ط®طھظٹط§ط±ظٹظ‹ط§ ظ„ظ…ظˆط¸ظپ ظ…ط­ط¯ط¯) â€” 0227.</summary>
public sealed class EmployeeAdvanceLinkedAccountInput
{
    public Guid AccountId { get; set; }
    public Guid? EmployeeId { get; set; }
    /// <summary>advance | treatment</summary>
    public string Kind { get; set; } = "advance";
    public string? Notes { get; set; }
}

