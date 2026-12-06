using System.Security.Cryptography;
using System.Text;
using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollStatutoryRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class PayrollStatutoryRepository
{
    public async Task<string?> GetBranchCodeAsync(Guid branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT code FROM branches WHERE id = @branchId", new { branchId }, cancellationToken: ct));
    }

    private static Task InsertTaxTransactionAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, PayrollTaxBalance balance, Guid runId,
        Guid employeeId, Guid? branchId, string type, decimal amount, string? taxYearCode, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_tax_transactions
                (id, company_id, tax_balance_id, run_id, employee_id, branch_id,
                 transaction_type, amount, source_reference, tax_year_code)
            VALUES (@Id, @CompanyId, @TaxBalanceId, @RunId, @EmployeeId, @BranchId,
                    @TransactionType, @Amount, @RunId, @TaxYearCode)
            """, new
        {
            Id = Guid.NewGuid(), CompanyId = balance.CompanyId, TaxBalanceId = balance.Id,
            RunId = runId, EmployeeId = employeeId, BranchId = branchId,
            TransactionType = type, Amount = amount, TaxYearCode = taxYearCode
        }, transaction, cancellationToken: ct));

    /// <summary>
    /// اختيار سياسة التأمينات: لا يوجد عمود فرع في جدول السياسات، لذلك يُدعم اصطلاح الكود
    /// (كود الفرع أو INS-{code} أو {code}-INS أو SOC-{code}) ثم سياسة عامة ثم أول سياسة سارية معتمدة.
    /// </summary>
    public async Task<PayrollInsurancePolicy?> GetInsurancePolicyAsync(string? branchCode, DateOnly asOf,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = (await connection.QueryAsync<PayrollInsurancePolicy>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                   minimum_basis AS MinimumBasis, maximum_basis AS MaximumBasis,
                   employee_rate AS EmployeeRate, employer_rate AS EmployerRate,
                   is_approved AS IsApproved, version AS Version
            FROM payroll_insurance_policies
            WHERE effective_from <= @asOf AND (effective_to IS NULL OR effective_to >= @asOf)
            ORDER BY is_approved DESC, effective_from DESC
            """, new { asOf }, cancellationToken: ct))).ToList();
        if (rows.Count == 0) return null;
        return PayrollInsurancePolicyMatcher.SelectByBranch(rows, branchCode);
    }

    public async Task<PayrollHealthInsuranceRule?> GetHealthInsuranceRuleAsync(DateOnly asOf,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollHealthInsuranceRule>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                   basis_expression AS BasisExpression, employee_rate AS EmployeeRate,
                   employer_rate AS EmployerRate, is_approved AS IsApproved
            FROM payroll_health_insurance_rules
            WHERE effective_from <= @asOf AND (effective_to IS NULL OR effective_to >= @asOf)
            ORDER BY is_approved DESC, effective_from DESC
            LIMIT 1
            """, new { asOf }, cancellationToken: ct));
    }

    public async Task<PayrollGrossUpPolicy?> GetGrossUpPolicyAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollGrossUpPolicy>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, solver_code AS SolverCode, tolerance AS Tolerance,
                   max_iterations AS MaxIterations, is_approved AS IsApproved
            FROM payroll_gross_up_policies
            ORDER BY is_approved DESC, code
            LIMIT 1
            """, cancellationToken: ct));
    }

    /// <summary>
    /// حفظ سياسة Gross-up: إدراج أو تحديث بكودها (ON CONFLICT code) — بلا حذف.
    /// طريقة الحل الوحيدة المدعومة حالياً "bisection" (نفس قيمة
    /// PayrollCalculationEngines.GrossUpSolverBisection)؛ التفاوت والحد الأقصى
    /// للتكرارات يجب أن يكونا موجبين.
    /// </summary>
    public async Task<Guid> SaveGrossUpPolicyAsync(PayrollGrossUpPolicy policy,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(policy.Code))
            throw new ArgumentException("Gross-up policy code is required.", nameof(policy));
        if (policy.Tolerance <= 0)
            throw new ArgumentException("Gross-up policy tolerance must be positive.", nameof(policy));
        if (policy.MaxIterations <= 0)
            throw new ArgumentException(
                "Gross-up policy max iterations must be positive.", nameof(policy));
        if (!string.Equals(policy.SolverCode?.Trim(), "bisection",
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"Unknown gross-up solver '{policy.SolverCode}'.", nameof(policy));

        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_gross_up_policies
                (id, code, solver_code, tolerance, max_iterations, is_approved)
            VALUES (@Id, @Code, @SolverCode, @Tolerance, @MaxIterations, @IsApproved)
            ON CONFLICT (code) DO UPDATE SET
                solver_code = EXCLUDED.solver_code,
                tolerance = EXCLUDED.tolerance,
                max_iterations = EXCLUDED.max_iterations,
                is_approved = EXCLUDED.is_approved
            RETURNING id
            """, new
        {
            Id = policy.Id == Guid.Empty ? Guid.NewGuid() : policy.Id,
            Code = policy.Code.Trim(),
            SolverCode = policy.SolverCode.Trim(),
            policy.Tolerance, policy.MaxIterations, policy.IsApproved
        }, cancellationToken: ct));
    }

    /// <summary>
    /// حفظ حصص التأمين الاجتماعي والصحي للدورة: رصيد واحد لكل (موظف/سياسة/نطاق/فرع)
    /// يُحدَّث بالقيمة الحالية، وحركات لكل دورة تُحذف وتُعاد (Idempotent).
    /// </summary>
    public async Task ReplaceInsuranceBalancesAsync(Guid runId, Guid companyId, Guid employeeId,
        Guid? branchId, string scopeType, PayrollInsurancePolicy? socialPolicy, InsuranceContributions social,
        PayrollHealthInsuranceRule? healthRule, InsuranceContributions health, DateOnly cumulativeFrom,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        using var transaction = await connection.BeginTransactionAsync(ct);

        if (socialPolicy is not null && social.Total != 0)
        {
            var balanceId = await UpsertInsuranceBalanceAsync(connection, transaction, companyId, employeeId,
                socialPolicy.Id, scopeType, branchId, social, cumulativeFrom, ct);
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM payroll_insurance_transactions WHERE run_id = @runId AND employee_id = @employeeId",
                new { runId, employeeId }, transaction, cancellationToken: ct));
            await InsertInsuranceTransactionAsync(connection, transaction, balanceId, runId, employeeId,
                "EMPLOYEE", social.Employee, ct);
            await InsertInsuranceTransactionAsync(connection, transaction, balanceId, runId, employeeId,
                "EMPLOYER", social.Employer, ct);
        }

        if (healthRule is not null && health.Total != 0)
        {
            var balanceId = await UpsertHealthBalanceAsync(connection, transaction, companyId, employeeId,
                healthRule.Id, health, ct);
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM payroll_health_insurance_transactions WHERE run_id = @runId AND employee_id = @employeeId",
                new { runId, employeeId }, transaction, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_health_insurance_transactions
                    (id, balance_id, run_id, employee_id, transaction_type, amount)
                VALUES (@Id, @BalanceId, @RunId, @EmployeeId, 'CONTRIBUTION', @Amount)
                """, new
            {
                Id = Guid.NewGuid(), BalanceId = balanceId, RunId = runId,
                EmployeeId = employeeId, Amount = health.Total
            }, transaction, cancellationToken: ct));
        }

        await transaction.CommitAsync(ct);
    }

    private static async Task<Guid> UpsertInsuranceBalanceAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, Guid companyId, Guid employeeId, Guid policyId,
        string scopeType, Guid? branchId, InsuranceContributions contributions, DateOnly cumulativeFrom,
        CancellationToken ct)
    {
        var existing = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM payroll_insurance_balances
            WHERE employee_id = @employeeId AND policy_id = @policyId
              AND scope_type = @scopeType AND branch_id IS NOT DISTINCT FROM @branchId
            LIMIT 1
            """, new { employeeId, policyId, scopeType, branchId }, transaction, cancellationToken: ct));

        if (existing is not null)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE payroll_insurance_balances SET
                    basis = @Basis, employee_contribution = @Employee,
                    employer_contribution = @Employer, total_contribution = @Total,
                    version = version + 1
                WHERE id = @Id
                """, new
            {
                Id = existing.Value, Basis = contributions.Basis, Employee = contributions.Employee,
                Employer = contributions.Employer, Total = contributions.Total
            }, transaction, cancellationToken: ct));
            return existing.Value;
        }

        var id = Guid.NewGuid();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_insurance_balances
                (id, company_id, employee_id, policy_id, scope_type, branch_id, basis,
                 employee_contribution, employer_contribution, total_contribution, cumulative_from)
            VALUES (@Id, @CompanyId, @EmployeeId, @PolicyId, @ScopeType, @BranchId, @Basis,
                    @Employee, @Employer, @Total, @CumulativeFrom)
            """, new
        {
            Id = id, CompanyId = companyId, EmployeeId = employeeId, PolicyId = policyId,
            ScopeType = scopeType, BranchId = branchId, Basis = contributions.Basis,
            Employee = contributions.Employee, Employer = contributions.Employer,
            Total = contributions.Total, CumulativeFrom = cumulativeFrom
        }, transaction, cancellationToken: ct));
        return id;
    }

    private static async Task<Guid> UpsertHealthBalanceAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, Guid companyId, Guid employeeId, Guid ruleId,
        InsuranceContributions contributions, CancellationToken ct)
    {
        var existing = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM payroll_health_insurance_balances
            WHERE employee_id = @employeeId AND rule_id = @ruleId
            LIMIT 1
            """, new { employeeId, ruleId }, transaction, cancellationToken: ct));

        if (existing is not null)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE payroll_health_insurance_balances SET
                    basis = @Basis, employee_contribution = @Employee,
                    employer_contribution = @Employer, total_contribution = @Total,
                    version = version + 1
                WHERE id = @Id
                """, new
            {
                Id = existing.Value, Basis = contributions.Basis, Employee = contributions.Employee,
                Employer = contributions.Employer, Total = contributions.Total
            }, transaction, cancellationToken: ct));
            return existing.Value;
        }

        var id = Guid.NewGuid();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_health_insurance_balances
                (id, company_id, employee_id, rule_id, basis,
                 employee_contribution, employer_contribution, total_contribution)
            VALUES (@Id, @CompanyId, @EmployeeId, @RuleId, @Basis,
                    @Employee, @Employer, @Total)
            """, new
        {
            Id = id, CompanyId = companyId, EmployeeId = employeeId, RuleId = ruleId,
            Basis = contributions.Basis, Employee = contributions.Employee,
            Employer = contributions.Employer, Total = contributions.Total
        }, transaction, cancellationToken: ct));
        return id;
    }

    private static Task InsertInsuranceTransactionAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, Guid balanceId, Guid runId, Guid employeeId,
        string side, decimal amount, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_insurance_transactions
                (id, company_id, balance_id, run_id, employee_id, transaction_type, amount, side)
            SELECT @Id, b.company_id, b.id, @RunId, @EmployeeId, 'CONTRIBUTION', @Amount, @Side
            FROM payroll_insurance_balances b WHERE b.id = @BalanceId
            """, new
        {
            Id = Guid.NewGuid(), BalanceId = balanceId, RunId = runId, EmployeeId = employeeId,
            Side = side, Amount = amount
        }, transaction, cancellationToken: ct));

    public async Task<IReadOnlyList<PayrollTaxPolicy>> ListTaxPoliciesAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var policies = (await connection.QueryAsync<PayrollTaxPolicy>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                   cumulative AS Cumulative, round_down_to_10 AS RoundDownTo10,
                   is_approved AS IsApproved, version AS Version
            FROM payroll_tax_policies ORDER BY effective_from DESC, code
            """, cancellationToken: ct))).ToList();
        foreach (var policy in policies) policy.Brackets = await ListTaxBracketsAsync(policy.Id, ct);
        return policies;
    }
}
