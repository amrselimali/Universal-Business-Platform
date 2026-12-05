using Ubp.Core.Models;

namespace Ubp.Core.Models;

public sealed class PayrollEmployerCostRow
{
    public Guid EmployeeId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public decimal GrossAmount { get; set; }
    public decimal EmployerCost { get; set; }
    public decimal EmployerInsurance { get; set; }
    public decimal EmployerHealth { get; set; }
}
