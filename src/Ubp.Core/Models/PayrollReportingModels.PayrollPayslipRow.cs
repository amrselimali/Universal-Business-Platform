using Ubp.Core.Models;

namespace Ubp.Core.Models;

public sealed class PayrollPayslipRow
{
    public string ItemCode { get; set; } = "";
    public decimal Amount { get; set; }
    public string? FormulaReference { get; set; }
}
