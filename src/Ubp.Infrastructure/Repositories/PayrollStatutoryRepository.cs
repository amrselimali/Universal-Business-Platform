using System.Security.Cryptography;
using System.Text;
using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public sealed record PayrollTaxPeriodKey(Guid CompanyId, Guid TaxPeriodId, string TaxYearCode,
    string PeriodCode, DateOnly From, DateOnly To);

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

/// <summary>حصص التأمين (موظف/صاحب عمل/وعاء) لأي محرك تأميني.</summary>
public readonly record struct InsuranceContributions(decimal Basis, decimal Employee, decimal Employer)
{
    public decimal Total => Employee + Employer;
    public static InsuranceContributions None => new(0m, 0m, 0m);
}

public sealed partial class PayrollStatutoryRepository : IPayrollStatutoryRepository
{
    private readonly IDbConnectionFactory _factory;

    public PayrollStatutoryRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<Guid> GetCompanyIdAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var id = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM app_settings LIMIT 1", cancellationToken: ct));
        return id ?? throw new InvalidOperationException("PAYROLL_COMPANY_NOT_CONFIGURED");
    }

    /// <summary>
    /// الفترة الضريبية ليست كياناً مستقلاً في هذا المخطط؛ لذلك يُشتق مُعرّف ثابت (Deterministic)
    /// من السنة والشهر حتى تبقى الأرصدة قابلة للتجميع دون جدول فترات ضريبية.
    /// </summary>
    public static Guid TaxPeriodId(DateOnly date)
    {
        var key = $"PAYROLL-TAX-{date.Year:D4}-{date.Month:D2}";
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash);
    }

    public static PayrollTaxPeriodKey PeriodKey(Guid companyId, DateOnly date)
    {
        var from = new DateOnly(date.Year, date.Month, 1);
        var to = from.AddMonths(1).AddDays(-1);
        return new PayrollTaxPeriodKey(companyId, TaxPeriodId(date), $"{date.Year:D4}",
            $"{date.Year:D4}-{date.Month:D2}", from, to);
    }

    public async Task<PayrollTaxPolicy?> GetTaxPolicyAsync(DateOnly asOf, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var policy = await connection.QuerySingleOrDefaultAsync<PayrollTaxPolicy>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                   cumulative AS Cumulative, is_approved AS IsApproved, version AS Version
            FROM payroll_tax_policies
            WHERE effective_from <= @asOf AND (effective_to IS NULL OR effective_to >= @asOf)
            ORDER BY is_approved DESC, effective_from DESC
            LIMIT 1
            """, new { asOf }, cancellationToken: ct));
        if (policy is null) return null;
        policy.Brackets = await ListTaxBracketsAsync(policy.Id, ct);
        return policy.Brackets.Count > 0 ? policy : null;
    }

    public async Task<IReadOnlyList<PayrollTaxBracket>> ListTaxBracketsAsync(Guid policyId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxBracket>(new CommandDefinition("""
            SELECT id AS Id, policy_id AS PolicyId, upper_limit AS UpperLimit,
                   rate AS Rate, bracket_order AS BracketOrder
            FROM payroll_tax_brackets WHERE policy_id = @policyId
            ORDER BY bracket_order, upper_limit
            """, new { policyId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollTaxExemption>> ListTaxExemptionsAsync(DateOnly asOf,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxExemption>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   exemption_type AS ExemptionType, amount AS Amount, percentage AS Percentage,
                   condition_expression AS ConditionExpression, effective_from AS EffectiveFrom,
                   effective_to AS EffectiveTo, is_active AS IsActive
            FROM payroll_tax_exemptions
            WHERE is_active AND effective_from <= @asOf
              AND (effective_to IS NULL OR effective_to >= @asOf)
            ORDER BY code
            """, new { asOf }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<PayrollTaxBalance?> GetTaxBalanceAsync(Guid employeeId, Guid taxPeriodId,
        string scopeType, Guid? branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollTaxBalance>(new CommandDefinition("""
            SELECT id AS Id, company_id AS CompanyId, tax_period_id AS TaxPeriodId,
                   employee_id AS EmployeeId, scope_type AS ScopeType, branch_id AS BranchId,
                   taxable_income_ytd AS TaxableIncomeYtd, tax_due_ytd AS TaxDueYtd,
                   tax_withheld_ytd AS TaxWithheldYtd, credit_balance AS CreditBalance,
                   last_run_id AS LastRunId, row_version AS RowVersion
            FROM payroll_tax_balances
            WHERE employee_id = @employeeId AND tax_period_id = @taxPeriodId
              AND scope_type = @scopeType AND branch_id IS NOT DISTINCT FROM @branchId
            LIMIT 1
            """, new { employeeId, taxPeriodId, scopeType, branchId }, cancellationToken: ct));
    }

    public async Task<PayrollTaxBalance> SaveTaxBalanceAsync(PayrollTaxBalance balance,
        CancellationToken ct = default)
    {
        if (!PayrollTaxScopes.IsValid(balance.ScopeType))
            throw new ArgumentException("Invalid payroll tax scope.", nameof(balance));
        if (string.Equals(balance.ScopeType, PayrollTaxScopes.Company, StringComparison.OrdinalIgnoreCase)
            && balance.BranchId is not null)
            throw new ArgumentException("Company tax scope cannot carry a branch id.", nameof(balance));

        await using var connection = await _factory.OpenAsync(ct);
        var existing = await GetTaxBalanceAsync(balance.EmployeeId, balance.TaxPeriodId,
            balance.ScopeType, balance.BranchId, ct);
        if (existing is null)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_tax_balances
                    (id, company_id, tax_period_id, employee_id, scope_type, branch_id,
                     taxable_income_ytd, tax_due_ytd, tax_withheld_ytd, credit_balance,
                     last_run_id, row_version)
                VALUES (@Id, @CompanyId, @TaxPeriodId, @EmployeeId, @ScopeType, @BranchId,
                        @TaxableIncomeYtd, @TaxDueYtd, @TaxWithheldYtd, @CreditBalance,
                        @LastRunId, 1)
                """, new
            {
                Id = balance.Id == Guid.Empty ? Guid.NewGuid() : balance.Id,
                balance.CompanyId, balance.TaxPeriodId, balance.EmployeeId, balance.ScopeType,
                balance.BranchId, balance.TaxableIncomeYtd, balance.TaxDueYtd,
                balance.TaxWithheldYtd, balance.CreditBalance, balance.LastRunId
            }, cancellationToken: ct));
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE payroll_tax_balances SET
                    taxable_income_ytd = @TaxableIncomeYtd, tax_due_ytd = @TaxDueYtd,
                    tax_withheld_ytd = @TaxWithheldYtd, credit_balance = @CreditBalance,
                    last_run_id = @LastRunId, row_version = row_version + 1
                WHERE id = @Id
                """, new
            {
                Id = existing.Id, balance.TaxableIncomeYtd, balance.TaxDueYtd,
                balance.TaxWithheldYtd, balance.CreditBalance, balance.LastRunId
            }, cancellationToken: ct));
        }
        return balance;
    }

    /// <summary>
    /// يسجّل حركات الضريبة للدورة بشكل Idempotent: تُحذف حركات نفس (الدورة/الموظف) أولاً
    /// ثم تُدرج القيمة الحالية حتى لا تتضاعف الأرصدة عند إعادة الحساب.
    /// </summary>
    public async Task ReplaceTaxTransactionsAsync(Guid runId, Guid employeeId, Guid taxPeriodId,
        string scopeType, Guid? branchId, decimal taxableIncome, decimal taxDue, decimal taxWithheld,
        string? taxYearCode = null, CancellationToken ct = default)
    {
        var balance = await GetTaxBalanceAsync(employeeId, taxPeriodId, scopeType, branchId, ct);
        if (balance is null) return;

        await using var connection = await _factory.OpenAsync(ct);
        using var transaction = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_tax_transactions WHERE run_id = @runId AND employee_id = @employeeId",
            new { runId, employeeId }, transaction, cancellationToken: ct));

        if (taxableIncome != 0)
            await InsertTaxTransactionAsync(connection, transaction, balance, runId, employeeId, branchId,
                "TAXABLE", taxableIncome, taxYearCode, ct);
        if (taxDue != 0)
            await InsertTaxTransactionAsync(connection, transaction, balance, runId, employeeId, branchId,
                "DUE", taxDue, taxYearCode, ct);
        if (taxWithheld != 0)
            await InsertTaxTransactionAsync(connection, transaction, balance, runId, employeeId, branchId,
                "WITHHELD", taxWithheld, taxYearCode, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>مجموع حركات السنة الضريبية للموظف (قبل أي حركة جديدة) — أساس الحساب التراكمي.</summary>
    public async Task<(decimal Taxable, decimal Due, decimal Withheld)> GetTaxYearToDateAsync(Guid employeeId,
        Guid taxPeriodId, string scopeType, Guid? branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var row = await connection.QuerySingleAsync<TaxYtdRow>(new CommandDefinition("""
            SELECT
                COALESCE(SUM(t.amount) FILTER (WHERE t.transaction_type = 'TAXABLE'), 0) AS Taxable,
                COALESCE(SUM(t.amount) FILTER (WHERE t.transaction_type = 'DUE'), 0) AS Due,
                COALESCE(SUM(t.amount) FILTER (WHERE t.transaction_type = 'WITHHELD'), 0) AS Withheld
            FROM payroll_tax_transactions t
            JOIN payroll_tax_balances b ON b.id = t.tax_balance_id
            WHERE t.employee_id = @employeeId AND b.tax_period_id = @taxPeriodId
              AND b.scope_type = @scopeType AND b.branch_id IS NOT DISTINCT FROM @branchId
            """, new { employeeId, taxPeriodId, scopeType, branchId }, cancellationToken: ct));
        return (row.Taxable, row.Due, row.Withheld);
    }

    private sealed class TaxYtdRow
    {
        public decimal Taxable { get; set; }
        public decimal Due { get; set; }
        public decimal Withheld { get; set; }
    }

    public async Task DeleteTaxTransactionsAsync(Guid runId, Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_tax_transactions WHERE run_id = @runId AND employee_id = @employeeId",
            new { runId, employeeId }, cancellationToken: ct));
    }
}
