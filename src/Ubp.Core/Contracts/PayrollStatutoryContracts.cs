using Ubp.Core.Models;
using Ubp.Core.Paging;

namespace Ubp.Core.Contracts;

/// <summary>واجهة المحركات القانونية (ضريبة/تأمين) — عقد في Core.</summary>
/// <summary>
/// قراءة وكتابة إعدادات الضريبة والتأمينات والتأمين الصحي والـ Gross-up على الجداول القائمة
/// فقط (payroll_tax_policies/brackets/exemptions/balances/transactions،
/// payroll_insurance_policies/balances/transactions، payroll_health_insurance_rules،
/// payroll_gross_up_policies) — بدون أي تغيير في المخطط أو الترحيلات.
/// </summary>
public interface IPayrollStatutoryRepository
{
    Task<Guid> GetCompanyIdAsync(CancellationToken ct = default);

    Task<PayrollTaxPolicy?> GetTaxPolicyAsync(DateOnly asOf, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollTaxBracket>> ListTaxBracketsAsync(Guid policyId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollTaxExemption>> ListTaxExemptionsAsync(DateOnly asOf, CancellationToken ct = default);
    Task<PayrollTaxBalance?> GetTaxBalanceAsync(Guid employeeId, Guid taxPeriodId, string scopeType,
        Guid? branchId, CancellationToken ct = default);
    Task<PayrollTaxBalance> SaveTaxBalanceAsync(PayrollTaxBalance balance, CancellationToken ct = default);
    Task ReplaceTaxTransactionsAsync(Guid runId, Guid employeeId, Guid taxPeriodId, string scopeType,
        Guid? branchId, decimal taxableIncome, decimal taxDue, decimal taxWithheld,
        string? taxYearCode = null, CancellationToken ct = default);
    Task<(decimal Taxable, decimal Due, decimal Withheld)> GetTaxYearToDateAsync(Guid employeeId,
        Guid taxPeriodId, string scopeType, Guid? branchId, CancellationToken ct = default);
    Task DeleteTaxTransactionsAsync(Guid runId, Guid employeeId, CancellationToken ct = default);
    Task<string?> GetBranchCodeAsync(Guid branchId, CancellationToken ct = default);

    Task<PayrollInsurancePolicy?> GetInsurancePolicyAsync(string? branchCode, DateOnly asOf,
        CancellationToken ct = default);
    Task<PayrollHealthInsuranceRule?> GetHealthInsuranceRuleAsync(DateOnly asOf, CancellationToken ct = default);
    Task<PayrollGrossUpPolicy?> GetGrossUpPolicyAsync(CancellationToken ct = default);

    Task<IReadOnlyList<PayrollTaxPolicy>> ListTaxPoliciesAsync(CancellationToken ct = default);
    Task<Guid> CreateTaxPolicyAsync(PayrollTaxPolicy policy, IReadOnlyList<PayrollTaxBracket> brackets,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollInsurancePolicy>> ListInsurancePoliciesAsync(CancellationToken ct = default);
    Task<Guid> CreateInsurancePolicyAsync(PayrollInsurancePolicy policy, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollHealthInsuranceRule>> ListHealthInsuranceRulesAsync(
        CancellationToken ct = default);
    Task<Guid> CreateHealthInsuranceRuleAsync(PayrollHealthInsuranceRule rule,
        CancellationToken ct = default);

    /// <summary>إعداد نطاق التراكم الضريبي للسنة (COMPANY/BRANCH) + سياسة نقل الرصيد بين الفروع.</summary>
    Task<PayrollTaxSettings?> GetTaxSettingsAsync(Guid companyId, string taxYearCode, DateOnly asOf,
        CancellationToken ct = default);
    Task<Guid> SaveTaxSettingsAsync(PayrollTaxSettings settings, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollGrossUpItemRule>> ListGrossUpRulesAsync(Guid? companyId, DateOnly asOf,
        CancellationToken ct = default);
    /// <summary>��� ������� �������� ������� �� ��� (���� ��� ����� ������).</summary>
    Task<int> CountTaxTransactionsAsync(string taxYearCode, CancellationToken ct = default);
    Task ReplaceInsuranceBalancesAsync(Guid runId, Guid companyId, Guid employeeId, Guid? branchId,
        string scopeType, PayrollInsurancePolicy? socialPolicy, InsuranceContributions social,
        PayrollHealthInsuranceRule? healthRule, InsuranceContributions health,
        DateOnly cumulativeFrom, CancellationToken ct = default);
}
