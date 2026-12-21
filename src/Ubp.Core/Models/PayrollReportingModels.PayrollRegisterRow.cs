using Ubp.Core.Models;

namespace Ubp.Core.Models;

public sealed class PayrollRegisterRow
{
    public Guid EmployeeId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? BranchName { get; set; }
    public string CurrencyCode { get; set; } = "";
    public decimal GrossAmount { get; set; }
    public decimal DeductionsAmount { get; set; }
    public decimal NetAmount { get; set; }
    public string CalculationVersion { get; set; } = "";
    /// <summary>إجمالي السجل يشمل موظفين محجوبين لا تظهر صفوفهم (0326).</summary>
    public bool IncludesHiddenEmployees { get; set; }
}
