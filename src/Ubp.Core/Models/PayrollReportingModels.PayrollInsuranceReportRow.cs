using Ubp.Core.Models;

namespace Ubp.Core.Models;

/// <summary>سطر تقرير التأمين لدورة واحدة (بند 13.2): الأوعية والحصص لكل موظف.</summary>
public sealed class PayrollInsuranceReportRow
{
    public Guid EmployeeId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string CurrencyCode { get; set; } = "";
    public decimal InsuranceBasis { get; set; }
    public decimal SocialEmployee { get; set; }
    public decimal SocialEmployer { get; set; }
    public decimal HealthBasis { get; set; }
    public decimal HealthEmployee { get; set; }
    public decimal HealthEmployer { get; set; }

    public decimal TotalEmployee => SocialEmployee + HealthEmployee;
    public decimal TotalEmployer => SocialEmployer + HealthEmployer;
}
