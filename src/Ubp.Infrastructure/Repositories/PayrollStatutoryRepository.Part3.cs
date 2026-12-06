using System.Security.Cryptography;
using System.Text;
using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollStatutoryRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class PayrollStatutoryRepository
{
    public async Task<Guid> CreateTaxPolicyAsync(PayrollTaxPolicy policy,
        IReadOnlyList<PayrollTaxBracket> brackets, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(policy.Code))
            throw new ArgumentException("Tax policy code is required.", nameof(policy));
        if (brackets.Count == 0)
            throw new ArgumentException("At least one tax bracket is required.", nameof(brackets));

        await using var connection = await _factory.OpenAsync(ct);
        using var transaction = await connection.BeginTransactionAsync(ct);
        var policyId = policy.Id == Guid.Empty ? Guid.NewGuid() : policy.Id;
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_tax_policies
                (id, code, effective_from, effective_to, cumulative, round_down_to_10, is_approved, version)
            VALUES (@Id, @Code, @EffectiveFrom, @EffectiveTo, @Cumulative, @RoundDownTo10, @IsApproved, 1)
            ON CONFLICT (code, effective_from) DO UPDATE SET
                effective_to = EXCLUDED.effective_to, cumulative = EXCLUDED.cumulative,
                round_down_to_10 = EXCLUDED.round_down_to_10,
                is_approved = EXCLUDED.is_approved, version = payroll_tax_policies.version + 1
            """, new
        {
            Id = policyId, policy.Code, policy.EffectiveFrom, policy.EffectiveTo,
            policy.Cumulative, policy.RoundDownTo10, policy.IsApproved
        }, transaction, cancellationToken: ct));

        var storedId = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
            "SELECT id FROM payroll_tax_policies WHERE code = @code AND effective_from = @from",
            new { code = policy.Code, from = policy.EffectiveFrom }, transaction, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_tax_brackets WHERE policy_id = @policyId",
            new { policyId = storedId }, transaction, cancellationToken: ct));
        var order = 0;
        // الترتيب داخل كل عمود (المادة 8) حسب الحد الأعلى، والأعمدة حسب حدها، وصفوف بلا
        // عمود (تنطبق على الكل) آخراً — حتى لا تختلط صفوف الأعمدة عند إعادة القراءة.
        foreach (var bracket in brackets
                     .OrderBy(x => x.IncomeBandUpperLimit ?? decimal.MaxValue)
                     .ThenBy(x => x.UpperLimit))
        {
            order++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_tax_brackets
                    (id, policy_id, upper_limit, rate, bracket_order, income_band_upper_limit)
                VALUES (@Id, @PolicyId, @UpperLimit, @Rate, @BracketOrder, @IncomeBandUpperLimit)
                """, new
            {
                Id = Guid.NewGuid(), PolicyId = storedId, bracket.UpperLimit, bracket.Rate,
                BracketOrder = bracket.BracketOrder > 0 ? bracket.BracketOrder : order,
                bracket.IncomeBandUpperLimit
            }, transaction, cancellationToken: ct));
        }
        await transaction.CommitAsync(ct);
        return storedId;
    }

    public async Task<IReadOnlyList<PayrollInsurancePolicy>> ListInsurancePoliciesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollInsurancePolicy>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                   minimum_basis AS MinimumBasis, maximum_basis AS MaximumBasis,
                   employee_rate AS EmployeeRate, employer_rate AS EmployerRate,
                   is_approved AS IsApproved, version AS Version
            FROM payroll_insurance_policies ORDER BY effective_from DESC, code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateInsurancePolicyAsync(PayrollInsurancePolicy policy,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(policy.Code))
            throw new ArgumentException("Insurance policy code is required.", nameof(policy));
        if (policy.EmployeeRate is < 0 or > 1 || policy.EmployerRate is < 0 or > 1)
            throw new ArgumentException("Insurance rates must be between 0 and 1.", nameof(policy));
        if (policy.MinimumBasis is { } min && policy.MaximumBasis is { } max && max < min)
            throw new ArgumentException("Insurance maximum basis must be >= minimum basis.", nameof(policy));

        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_insurance_policies
                (id, code, effective_from, effective_to, minimum_basis, maximum_basis,
                 employee_rate, employer_rate, is_approved)
            VALUES (@Id, @Code, @EffectiveFrom, @EffectiveTo, @MinimumBasis, @MaximumBasis,
                    @EmployeeRate, @EmployerRate, @IsApproved)
            ON CONFLICT (code, effective_from) DO UPDATE SET
                effective_to = EXCLUDED.effective_to,
                minimum_basis = EXCLUDED.minimum_basis, maximum_basis = EXCLUDED.maximum_basis,
                employee_rate = EXCLUDED.employee_rate, employer_rate = EXCLUDED.employer_rate,
                is_approved = EXCLUDED.is_approved, version = payroll_insurance_policies.version + 1
            RETURNING id
            """, new
        {
            Id = policy.Id == Guid.Empty ? Guid.NewGuid() : policy.Id, policy.Code,
            policy.EffectiveFrom, policy.EffectiveTo, policy.MinimumBasis, policy.MaximumBasis,
            policy.EmployeeRate, policy.EmployerRate, policy.IsApproved
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollHealthInsuranceRule>> ListHealthInsuranceRulesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollHealthInsuranceRule>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                   basis_expression AS BasisExpression, employee_rate AS EmployeeRate,
                   employer_rate AS EmployerRate, is_approved AS IsApproved
            FROM payroll_health_insurance_rules ORDER BY effective_from DESC, code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateHealthInsuranceRuleAsync(PayrollHealthInsuranceRule rule,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rule.Code) || string.IsNullOrWhiteSpace(rule.BasisExpression))
            throw new ArgumentException("Health rule code and basis expression are required.", nameof(rule));
        if (rule.EmployeeRate is < 0 or > 1 || rule.EmployerRate is < 0 or > 1)
            throw new ArgumentException("Health rates must be between 0 and 1.", nameof(rule));

        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_health_insurance_rules
                (id, code, effective_from, effective_to, basis_expression,
                 employee_rate, employer_rate, is_approved)
            VALUES (@Id, @Code, @EffectiveFrom, @EffectiveTo, @BasisExpression,
                    @EmployeeRate, @EmployerRate, @IsApproved)
            ON CONFLICT (code, effective_from) DO UPDATE SET
                effective_to = EXCLUDED.effective_to,
                basis_expression = EXCLUDED.basis_expression, employee_rate = EXCLUDED.employee_rate,
                employer_rate = EXCLUDED.employer_rate, is_approved = EXCLUDED.is_approved,
                version = payroll_health_insurance_rules.version + 1
            RETURNING id
            """, new
        {
            Id = rule.Id == Guid.Empty ? Guid.NewGuid() : rule.Id, rule.Code,
            rule.EffectiveFrom, rule.EffectiveTo, rule.BasisExpression,
            rule.EmployeeRate, rule.EmployerRate, rule.IsApproved
        }, cancellationToken: ct));
    }

    public async Task<PayrollTaxSettings?> GetTaxSettingsAsync(Guid companyId, string taxYearCode,
        DateOnly asOf, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollTaxSettings>(new CommandDefinition("""
            SELECT id AS Id, company_id AS CompanyId, tax_year_code AS TaxYearCode,
                   scope_type AS ScopeType, branch_carry_policy AS BranchCarryPolicy,
                   effective_from AS EffectiveFrom, effective_to AS EffectiveTo, status AS Status,
                   approved_by AS ApprovedBy, approved_at AS ApprovedAt, version AS Version
            FROM payroll_tax_settings
            WHERE company_id = @companyId AND tax_year_code = @taxYearCode
              AND effective_from <= @asOf AND (effective_to IS NULL OR effective_to >= @asOf)
            ORDER BY (status = 'approved') DESC, effective_from DESC
            LIMIT 1
            """, new { companyId, taxYearCode, asOf }, cancellationToken: ct));
    }

    /// <summary>
    /// حفظ إعداد نطاق الضريبة. يُمنع تغيير النطاق بعد أول حركة ضريبية معتمدة في السنة
    /// إلا بإجراء موثق (بند ب.3) — الحماية هنا على مستوى الخدمة، والقاعدة تحفظ التاريخ.
    /// </summary>
    public async Task<Guid> SaveTaxSettingsAsync(PayrollTaxSettings settings, CancellationToken ct = default)
    {
        if (!PayrollTaxScopes.IsValid(settings.ScopeType))
            throw new ArgumentException("Invalid tax accumulation scope.", nameof(settings));
        if (string.IsNullOrWhiteSpace(settings.TaxYearCode))
            throw new ArgumentException("Tax year code is required.", nameof(settings));

        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_tax_settings
                (id, company_id, tax_year_code, scope_type, branch_carry_policy,
                 effective_from, effective_to, status, approved_by, approved_at, version)
            VALUES (@Id, @CompanyId, @TaxYearCode, @ScopeType, @BranchCarryPolicy,
                    @EffectiveFrom, @EffectiveTo, @Status, @ApprovedBy, @ApprovedAt, 1)
            ON CONFLICT (company_id, tax_year_code, effective_from) DO UPDATE SET
                scope_type = EXCLUDED.scope_type,
                branch_carry_policy = EXCLUDED.branch_carry_policy,
                effective_to = EXCLUDED.effective_to, status = EXCLUDED.status,
                approved_by = EXCLUDED.approved_by, approved_at = EXCLUDED.approved_at,
                version = payroll_tax_settings.version + 1
            RETURNING id
            """, new
        {
            Id = settings.Id == Guid.Empty ? Guid.NewGuid() : settings.Id, settings.CompanyId,
            settings.TaxYearCode, settings.ScopeType, settings.BranchCarryPolicy,
            settings.EffectiveFrom, settings.EffectiveTo, settings.Status,
            settings.ApprovedBy, settings.ApprovedAt
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollGrossUpItemRule>> ListGrossUpRulesAsync(Guid? companyId,
        DateOnly asOf, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollGrossUpItemRule>(new CommandDefinition("""
            SELECT id AS Id, company_id AS CompanyId, payroll_item_id AS PayrollItemId,
                   shoulder_type AS ShoulderType, shoulder_value AS ShoulderValue,
                   max_amount AS MaxAmount, is_active AS IsActive,
                   effective_from AS EffectiveFrom, effective_to AS EffectiveTo, version AS Version
            FROM payroll_gross_up_shoulders
            WHERE is_active AND effective_from <= @asOf
              AND (effective_to IS NULL OR effective_to >= @asOf)
              AND (company_id IS NULL OR company_id = @companyId)
            ORDER BY payroll_item_id, effective_from DESC
            """, new { companyId, asOf }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>كل فترات نطاق التراكم الضريبي المحفوظة للشركة والسنة مرتبة من الأقدم — فترات النطاق (0268).</summary>
    public async Task<IReadOnlyList<PayrollTaxSettings>> ListTaxSettingsAsync(Guid companyId,
        string taxYearCode, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxSettings>(new CommandDefinition("""
            SELECT id AS Id, company_id AS CompanyId, tax_year_code AS TaxYearCode,
                   scope_type AS ScopeType, branch_carry_policy AS BranchCarryPolicy,
                   effective_from AS EffectiveFrom, effective_to AS EffectiveTo, status AS Status,
                   approved_by AS ApprovedBy, approved_at AS ApprovedAt, version AS Version
            FROM payroll_tax_settings
            WHERE company_id = @companyId AND tax_year_code = @taxYearCode
            ORDER BY effective_from
            """, new { companyId, taxYearCode }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>عدد الحركات الضريبية في السنة — يُستخدم لقفل تغيير نطاق التراكم بعد أول اعتماد.</summary>
    public async Task<int> CountTaxTransactionsAsync(string taxYearCode, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*) FROM payroll_tax_transactions
            WHERE tax_year_code = @taxYearCode
            """, new { taxYearCode }, cancellationToken: ct));
    }

    /// <summary>
    /// عدد الحركات الضريبية المنشورة في نطاق فترة [from, to] — تُحسب من دورة المرتبات
    /// التي أنشأت الحركة (تداخل فترة راتب الدورة مع الفترة): تعديل نطاق فترة بها حركات
    /// منشورة يبقى مسدوداً، أما فترة جديدة لاحقة بنطاق مختلف فمسموحة (0268).
    /// </summary>
    public async Task<int> CountTaxTransactionsInRangeAsync(Guid companyId, string taxYearCode,
        DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*) FROM payroll_tax_transactions t
            JOIN payroll_runs r ON r.id = t.run_id
            WHERE t.company_id = @companyId AND t.tax_year_code = @taxYearCode
              AND r.salary_from <= @to AND r.salary_to >= @from
            """, new { companyId, taxYearCode, from, to }, cancellationToken: ct));
    }
}
