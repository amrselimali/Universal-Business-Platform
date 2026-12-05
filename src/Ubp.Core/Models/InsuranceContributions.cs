namespace Ubp.Core.Models;

/// <summary>حصص التأمين (موظف/صاحب عمل/وعاء) لأي محرك تأميني.</summary>
public readonly record struct InsuranceContributions(decimal Basis, decimal Employee, decimal Employer)
{
    public decimal Total => Employee + Employer;
    public static InsuranceContributions None => new(0m, 0m, 0m);
}
