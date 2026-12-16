using Ubp.Core.Models;

namespace Ubp.Core.Models;

public sealed class PayrollSettlementSummary
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeName { get; set; } = "";
    public DateOnly TerminationDate { get; set; }
    public decimal NetSettlement { get; set; }
    public string Status { get; set; } = "";
    public string SettlementType { get; set; } = "";
    public DateTime? PaidAt { get; set; }
    /// <summary>بيانات الإلغاء إن أُلغيت (المرحلة 4) — تبقى ظاهرة في السجل بلا حذف.</summary>
    public DateTime? CancelledAt { get; set; }
    public string? CancelledByName { get; set; }
    public string? CancelNote { get; set; }
}
