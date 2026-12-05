using Ubp.Core.Models;

namespace Ubp.Core.Models;

public sealed class PayrollVarianceRow
{
    public Guid EmployeeId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public decimal CurrentNet { get; set; }
    public decimal PreviousNet { get; set; }
    public decimal Difference { get; set; }
}
