using Ubp.Core.Models;

namespace Ubp.Core.Models;

public sealed class PayrollTaxAccumulationRow
{
    public Guid EmployeeId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string ScopeType { get; set; } = "";
    public decimal TaxableIncomeYtd { get; set; }
    public decimal TaxDueYtd { get; set; }
    public decimal TaxWithheldYtd { get; set; }
    public decimal CreditBalance { get; set; }
}
