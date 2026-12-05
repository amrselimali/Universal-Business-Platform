namespace Ubp.Core.Models;

/// <summary>إجماليات دورة المرتبات (عرض) — نُقلت إلى Core ليفصل عقد الواجهة عن التخزين.</summary>
public sealed class PayrollRunTotals
{
    public int EmployeeCount { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal DeductionsAmount { get; set; }
    public decimal NetAmount { get; set; }
    public int IssueCount { get; set; }
    public int BlockingIssueCount { get; set; }
}
