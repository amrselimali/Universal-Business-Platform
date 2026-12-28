namespace Ubp.Core.Models;

/// <summary>مصادر زر «توزيع على الفروع» — 0371.</summary>
public static class BranchDistributionSources
{
    public const string Advance = "advance";
    public const string Penalty = "penalty";
    public const string Expense = "expense";
    public static readonly string[] All = { Advance, Penalty, Expense };
}

/// <summary>نوع تحميل سطر التوزيع: على حساب من الشجرة أو على مرتب موظف — 0371.</summary>
public static class BranchDistributionChargeTypes
{
    public const string Account = "account";
    public const string Payroll = "payroll";
    public static readonly string[] All = { Account, Payroll };
}

public sealed class BranchDistributionLineInput
{
    public Guid BranchId { get; set; }
    public decimal Amount { get; set; }
    /// <summary>account | payroll.</summary>
    public string ChargeType { get; set; } = BranchDistributionChargeTypes.Account;
    public Guid? AccountId { get; set; }
    public Guid? EmployeeId { get; set; }
}

public sealed class BranchDistributionInput
{
    /// <summary>advance | penalty | expense. للجزاء المعرّف هو سطر قيد التحميل.</summary>
    public string SourceType { get; set; } = BranchDistributionSources.Advance;
    public Guid SourceId { get; set; }
    public DateTime DistributionDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }
    public List<BranchDistributionLineInput> Lines { get; set; } = new();
    public decimal TotalAmount => Lines.Sum(l => l.Amount);
}

/// <summary>معاينة التوزيع قبل الحفظ: سقف المبلغ القابل للتوزيع وحالة الربط — 0371.</summary>
public sealed class BranchDistributionPreview
{
    public string SourceType { get; set; } = "";
    public Guid SourceId { get; set; }
    public Guid SourceBranchId { get; set; }
    public string? SourceBranchName { get; set; }
    public string? SourceDocNo { get; set; }
    public string? SourceLabel { get; set; }
    /// <summary>المتبقي القابل للتوزيع الآن (بعد توزيعات سابقة).</summary>
    public decimal AvailableAmount { get; set; }
    public decimal AlreadyDistributed { get; set; }
    public bool ClearingAccountLinked { get; set; }
    public string? ClearingAccountName { get; set; }
}

public sealed class BranchDistributionResult
{
    public Guid Id { get; set; }
    public string? DocNo { get; set; }
    public string SourceType { get; set; } = "";
    public Guid SourceId { get; set; }
    public Guid SourceBranchId { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal RemainingAmount { get; set; }
    public IReadOnlyList<Guid> CreatedAdvanceIds { get; set; } = Array.Empty<Guid>();
    public IReadOnlyList<Guid> JournalEntryIds { get; set; } = Array.Empty<Guid>();
}
