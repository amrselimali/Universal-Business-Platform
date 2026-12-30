namespace Ubp.Core.Models;

public sealed class TrialBalanceRow
{
    public Guid AccountId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public string AccountType { get; set; } = "";
    public short Level { get; set; }
    /// <summary>حساب معطّل لكن ما زال له رصيد — يُعرض حتى لا يختل توازن الميزان.</summary>
    public bool IsActive { get; set; } = true;
    public decimal OpeningDebit { get; set; }
    public decimal OpeningCredit { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }

    private decimal Net => OpeningDebit + Debit - OpeningCredit - Credit;
    public decimal ClosingDebit => Net > 0 ? Net : 0;
    public decimal ClosingCredit => Net < 0 ? -Net : 0;

    public string DisplayName(bool english) =>
        english && !string.IsNullOrWhiteSpace(NameEn) ? NameEn! : NameAr;
}

public sealed class TrialBalanceReport
{
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    /// <summary>الفروع المطلوبة؛ مصفوفة فارغة = كل الفروع (8ج).</summary>
    public Guid[] BranchIds { get; set; } = Array.Empty<Guid>();
    public IReadOnlyList<TrialBalanceRow> Rows { get; set; } = Array.Empty<TrialBalanceRow>();
    public decimal TotalOpeningDebit => Rows.Sum(r => r.OpeningDebit);
    public decimal TotalOpeningCredit => Rows.Sum(r => r.OpeningCredit);
    public decimal TotalDebit => Rows.Sum(r => r.Debit);
    public decimal TotalCredit => Rows.Sum(r => r.Credit);
    public decimal TotalClosingDebit => Rows.Sum(r => r.ClosingDebit);
    public decimal TotalClosingCredit => Rows.Sum(r => r.ClosingCredit);
    public bool IsBalanced => TotalDebit == TotalCredit && TotalOpeningDebit == TotalOpeningCredit;

    /// <summary>
    /// قيود ما زالت مسودة داخل نطاق التقرير (مثل مسودات شفت بانتظار «اعتماد المراجعة»)
    /// — لا تدخل `gl_balances` وبالتالي لا تظهر في الميزان قبل ترحيلها.
    /// </summary>
    public int DraftEntries { get; set; }
    public decimal DraftDebit { get; set; }
    public decimal DraftCredit { get; set; }
    public bool HasDrafts => DraftEntries > 0;
    /// <summary>
    /// نتيجة فحص المطابقة الدائم الذي يعمل مع كل ميزان: مقارنة الأرصدة
    /// الشهرية المجمّعة بمجموع سطور القيود المرحّلة لكل فرع وشهر وحساب
    /// حتى شهر تاريخ «إلى». القائمة مقصوصة للعرض، والعدد هو الإجمالي.
    /// </summary>
    public IReadOnlyList<GlBalanceMismatch> GlMismatches { get; set; } =
        Array.Empty<GlBalanceMismatch>();
    public int GlMismatchCount { get; set; }
    public bool HasGlMismatch => GlMismatchCount > 0;
}

/// <summary>اختلاف واحد بين الرصيد الشهري المجمّع وسطور القيود المرحّلة.</summary>
public sealed class GlBalanceMismatch
{
    public DateTime PeriodMonth { get; set; }
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = "";
    public string AccountName { get; set; } = "";
    /// <summary>المدين والدائن في الأرصدة الشهرية المجمّعة.</summary>
    public decimal AggregatedDebit { get; set; }
    public decimal AggregatedCredit { get; set; }
    /// <summary>المدين والدائن من سطور القيود المرحّلة نفسها.</summary>
    public decimal JournalDebit { get; set; }
    public decimal JournalCredit { get; set; }
    public decimal DebitDifference => AggregatedDebit - JournalDebit;
    public decimal CreditDifference => AggregatedCredit - JournalCredit;
    /// <summary>إجمالي عدد الاختلافات قبل قصّ القائمة للعرض.</summary>
    public int TotalCount { get; set; }
}

public sealed class LedgerCursor
{
    public DateTime EntryDate { get; set; }
    public Guid LineId { get; set; }
    public decimal Balance { get; set; }

    public static LedgerCursor? From(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Split('|');
        if (parts.Length != 3) return null;
        if (!DateTime.TryParse(parts[0], out var date)) return null;
        if (!Guid.TryParse(parts[1], out var id)) return null;
        if (!decimal.TryParse(parts[2], System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var balance)) return null;
        return new LedgerCursor { EntryDate = date, LineId = id, Balance = balance };
    }

    public string ToToken() =>
        $"{EntryDate:yyyy-MM-dd}|{LineId}|{Balance.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
}

public sealed class LedgerRequest
{
    public Guid AccountId { get; set; }
    public Guid? BranchId { get; set; }
    /// <summary>عدة فروع (8ج)؛ عند تعبئتها تتقدم على <see cref="BranchId"/>.</summary>
    public Guid[] BranchIds { get; set; } = Array.Empty<Guid>();
    public DateTime From { get; set; } = new(DateTime.Today.Year, 1, 1);
    public DateTime To { get; set; } = DateTime.Today;
    public bool IncludeChildren { get; set; } = true;
    public int PageSize { get; set; } = 50;
    /// <summary>يرى أسماء الإدارة العليا في عمود الموظف؛ غيره تُقنَّع — 0326.</summary>
    public bool CanViewSeniorManagement { get; set; }
    public LedgerCursor? Cursor { get; set; }
}

public sealed class LedgerRow
{
    public Guid LineId { get; set; }
    public Guid EntryId { get; set; }
    public string? EntryNo { get; set; }
    public DateTime EntryDate { get; set; }
    public string? JournalCode { get; set; }
    public string? Description { get; set; }
    public string? Reference { get; set; }
    public string? AccountCode { get; set; }
    public string? AccountName { get; set; }
    public string? CostCenterName { get; set; }
    public string? PartyName { get; set; }
    /// <summary>اسم الموظف على السطر (سلف الموظفين/العلاج/الشكاوى) — 0221.</summary>
    public string? EmployeeName { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal RunningBalance { get; set; }
}

public sealed class LedgerPage
{
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = "";
    public string AccountName { get; set; } = "";
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public decimal OpeningBalance { get; set; }
    public decimal PeriodDebit { get; set; }
    public decimal PeriodCredit { get; set; }
    public decimal ClosingBalance => OpeningBalance + PeriodDebit - PeriodCredit;
    public IReadOnlyList<LedgerRow> Rows { get; set; } = Array.Empty<LedgerRow>();
    public string? NextCursor { get; set; }
    public bool HasMore { get; set; }

    /// <summary>قيود مسودة على نفس الحساب/الفروع/الفترة — غير مرحّلة فلا تظهر في الحركة.</summary>
    public int DraftEntries { get; set; }
    public decimal DraftDebit { get; set; }
    public decimal DraftCredit { get; set; }
    public bool HasDrafts => DraftEntries > 0;
}

public sealed class PartyStatementRow
{
    public Guid EntryId { get; set; }
    public string? EntryNo { get; set; }
    public DateTime EntryDate { get; set; }
    public string? Description { get; set; }
    public string? Reference { get; set; }
    public string? AccountCode { get; set; }
    public string? AccountName { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal RunningBalance { get; set; }
}

public sealed class PartyStatementReport
{
    public string PartyName { get; set; } = "";
    public char PartyType { get; set; } = 'C';
    public Guid PartyId { get; set; }
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public decimal OpeningBalance { get; set; }
    public decimal TotalDebit { get; set; }
    public decimal TotalCredit { get; set; }
    public decimal ClosingBalance => OpeningBalance + TotalDebit - TotalCredit;
    public IReadOnlyList<PartyStatementRow> Rows { get; set; } = Array.Empty<PartyStatementRow>();
}

public sealed class CostCenterAnalysisRow
{
    public Guid? CostCenterId { get; set; }
    public string? Code { get; set; }
    public string? Name { get; set; }
    public short Level { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal Net => Debit - Credit;
}

public sealed class StockVsGlRow
{
    public Guid? CategoryId { get; set; }
    public string CategoryName { get; set; } = "";
    public string? AccountCode { get; set; }
    public string? AccountName { get; set; }
    public decimal StockValue { get; set; }
    public decimal GlBalance { get; set; }
    public decimal Difference => StockValue - GlBalance;
    public bool IsMatched => Difference == 0;
}

public sealed class StockPostingCandidate
{
    public Guid DocumentId { get; set; }
    public string? DocNo { get; set; }
    public string DocType { get; set; } = "";
    public DateTime DocDate { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public decimal TotalCost { get; set; }
    public Guid? EntryId { get; set; }
    public string? EntryNo { get; set; }
    public bool IsMissingAccounts { get; set; }
}

public sealed class StockPostingPreview
{
    public StockPostingCandidate Document { get; set; } = new();
    public IReadOnlyList<JournalEntryLineInput> Lines { get; set; } = Array.Empty<JournalEntryLineInput>();
    public string? ErrorKey { get; set; }
    public bool CanPost => ErrorKey is null && Lines.Count > 0;
}

/// <summary>سطر تحويل واحد في كشف حساب الجاري بين فرعين — من منظور الفرع المختار.</summary>
public sealed class BranchCurrentStatementRow
{
    public Guid SettlementId { get; set; }
    public DateTime DocDate { get; set; }
    /// <summary>مستند التحويل: رقم الحجز المنشأ في الفرع الهدف.</summary>
    public string? DocumentNo { get; set; }
    /// <summary>رقم قيد الجاري في الفرع المختار.</summary>
    public string? EntryNo { get; set; }
    /// <summary>العميلة في الفرع المختار، والمقابلة في الفرع الآخر.</summary>
    public string CustomerName { get; set; } = "";
    public string CounterCustomerName { get; set; } = "";
    /// <summary>تحويل صادر من الفرع المختار إلى المقابل (له عليه).</summary>
    public bool IsOutgoing { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal RunningBalance { get; set; }
}

/// <summary>
/// كشف حساب الجاري بين فرعين من مستندات التحويل المرحّلة نفسها — بلا
/// جدول أرصدة منفصل: الصادر من الفرع المختار مدين (له على المقابل)
/// والوارد إليه دائن (عليه للمقابل)، كما في قيدي الجاري — 0379.
/// </summary>
public sealed class BranchCurrentStatementReport
{
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public Guid CounterBranchId { get; set; }
    public string CounterBranchName { get; set; } = "";
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    /// <summary>رصيد أول المدة: صافي التحويلات قبل تاريخ «من» (الموجب له).</summary>
    public decimal OpeningBalance { get; set; }
    public decimal TotalDebit { get; set; }
    public decimal TotalCredit { get; set; }
    /// <summary>إجمالي له على الفرع المقابل في الفترة، وإجمالي عليه له.</summary>
    public decimal TotalFor => TotalDebit;
    public decimal TotalAgainst => TotalCredit;
    public decimal ClosingBalance => OpeningBalance + TotalDebit - TotalCredit;
    public IReadOnlyList<BranchCurrentStatementRow> Rows { get; set; } =
        Array.Empty<BranchCurrentStatementRow>();
}
