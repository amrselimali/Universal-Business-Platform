using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollConfigurationRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class PayrollConfigurationRepository
{
    public async Task<int> SyncSeededItemAccountsAsync(Guid? previousLiveDeduction,
        Guid? liveDeduction, Guid? previousSalaryExpense, Guid? salaryExpense,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var updated = 0;
        if (liveDeduction is not null)
            updated += await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE payroll_items SET account_id = @liveDeduction
                WHERE code IN ('LOAN_DEDUCTION', 'PENALTY_DEDUCTION', 'ABSENCE_DEDUCTION',
                              'EMPLOYEE_SESSION_DEDUCTION')
                  AND (account_id IS NULL OR account_id = @previousLiveDeduction)
                """, new { liveDeduction, previousLiveDeduction }, cancellationToken: ct));
        if (salaryExpense is not null)
            updated += await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE payroll_items SET account_id = @salaryExpense
                WHERE code = 'OVERTIME'
                  AND (account_id IS NULL OR account_id = @previousSalaryExpense)
                """, new { salaryExpense, previousSalaryExpense }, cancellationToken: ct));
        return updated;
    }

    public async Task<Guid> AddItemVersionAsync(PayrollItemVersion version, CancellationToken ct = default)
    {
        if (version.EffectiveTo is not null && version.EffectiveTo < version.EffectiveFrom)
            throw new ArgumentException("Payroll item version effective range is invalid.", nameof(version));
        if (version.MinimumValue is not null && version.MaximumValue is not null &&
            version.MaximumValue < version.MinimumValue)
            throw new ArgumentException("Payroll item version limits are invalid.", nameof(version));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_item_versions
                (id, payroll_item_id, effective_from, effective_to, calculation_type, formula_code,
                 minimum_value, maximum_value, rounding_mode, is_approved)
            VALUES (@Id, @PayrollItemId, @EffectiveFrom, @EffectiveTo, @CalculationType, @FormulaCode,
                @MinimumValue, @MaximumValue, @RoundingMode, @IsApproved)
            RETURNING id
            """, version, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollGroup>> ListGroupsAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollGroup>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   is_active AS IsActive, version AS Version
            FROM payroll_groups ORDER BY code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateGroupAsync(PayrollGroup group, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(group.Code) || string.IsNullOrWhiteSpace(group.NameAr))
            throw new ArgumentException("Payroll group code and Arabic name are required.", nameof(group));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_groups (id, code, name_ar, name_en, is_active)
            VALUES (@Id, @Code, @NameAr, @NameEn, @IsActive)
            ON CONFLICT (code) DO UPDATE SET name_ar = EXCLUDED.name_ar, name_en = EXCLUDED.name_en,
                is_active = EXCLUDED.is_active, version = payroll_groups.version + 1
            RETURNING id
            """, new
        {
            Id = group.Id == Guid.Empty ? Guid.NewGuid() : group.Id, group.Code, group.NameAr,
            group.NameEn, group.IsActive
        }, cancellationToken: ct));
    }

    public async Task<Guid> CreateDataSourceAsync(PayrollDataSource source, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source.Code) || string.IsNullOrWhiteSpace(source.NameAr))
            throw new ArgumentException("Payroll data source code and Arabic name are required.", nameof(source));
        ValidateDataSourceProvider(source);
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_data_sources (id, code, name_ar, provider_code, aggregation_code, include_cancelled)
            VALUES (@Id, @Code, @NameAr, @ProviderCode, @AggregationCode, @IncludeCancelled)
            RETURNING id
            """, new
        {
            Id = source.Id == Guid.Empty ? Guid.NewGuid() : source.Id, source.Code, source.NameAr,
            source.ProviderCode, source.AggregationCode, source.IncludeCancelled
        }, cancellationToken: ct));
    }

    /// <summary>تحقق مشترك للإنشاء والتعديل: المزود مسجل في الكتالوج والتجميع من الستة المعتمدة.
    /// مزود غير مسجل كان ينشئ مصدراً مانعاً لكل دورة — يُرفض هنا قبل الحفظ.</summary>
    private static void ValidateDataSourceProvider(PayrollDataSource source)
    {
        if (!PayrollProviderCatalog.IsRegistered(source.ProviderCode))
            throw new ValidationAppException("validation.payroll_source_provider_unknown",
                new Dictionary<string, string> { ["provider"] = source.ProviderCode ?? "" });
        if (!PayrollDataProviderAggregations.IsValid(source.AggregationCode))
            throw new ValidationAppException("validation.payroll_source_aggregation_unknown",
                new Dictionary<string, string> { ["aggregation"] = source.AggregationCode ?? "" });
    }

    public async Task UpdateDataSourceAsync(PayrollDataSource source, CancellationToken ct = default)
    {
        if (source.Id == Guid.Empty)
            throw new ArgumentException("Payroll data source id is required.", nameof(source));
        if (string.IsNullOrWhiteSpace(source.NameAr))
            throw new ArgumentException("Payroll data source Arabic name is required.", nameof(source));
        ValidateDataSourceProvider(source);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_data_sources
            SET name_ar = @NameAr, provider_code = @ProviderCode,
                aggregation_code = @AggregationCode, include_cancelled = @IncludeCancelled,
                version = version + 1
            WHERE id = @Id
            """, new
        {
            source.Id, source.NameAr, source.ProviderCode, source.AggregationCode,
            source.IncludeCancelled
        }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task SetDataSourceActiveAsync(Guid sourceId, bool isActive, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_data_sources
            SET is_active = @isActive, version = version + 1
            WHERE id = @sourceId
            """, new { sourceId, isActive }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task DeleteDataSourceAsync(Guid sourceId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        // لقطة واحدة تكفي للمنع: التخصيصات معلقة باللقطات، فاللقطة دليل استخدام.
        var used = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM payroll_source_snapshots WHERE data_source_id = @sourceId
            """, new { sourceId }, cancellationToken: ct));
        if (used > 0)
            throw new ValidationAppException("validation.payroll_source_in_use");
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM payroll_data_sources WHERE id = @sourceId
            """, new { sourceId }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task<Guid> CreateFormulaAsync(PayrollFormula formula, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(formula.Code) || string.IsNullOrWhiteSpace(formula.Expression))
            throw new ArgumentException("Formula code and expression are required.", nameof(formula));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_formulas (id, code, name_ar, expression)
            VALUES (@Id, @Code, @NameAr, @Expression)
            ON CONFLICT (code) DO UPDATE SET name_ar = EXCLUDED.name_ar,
                expression = EXCLUDED.expression, version = payroll_formulas.version + 1
            RETURNING id
            """, new
        {
            Id = formula.Id == Guid.Empty ? Guid.NewGuid() : formula.Id,
            formula.Code, formula.NameAr, formula.Expression
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollDistributionRule>> ListDistributionRulesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollDistributionRule>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   method AS Method, params::text AS Params, is_active AS IsActive,
                   version AS Version, created_by AS CreatedBy, created_at AS CreatedAt,
                   updated_by AS UpdatedBy, updated_at AS UpdatedAt
            FROM payroll_distribution_rules ORDER BY code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateDistributionRuleAsync(PayrollDistributionRule rule,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rule.Code) || string.IsNullOrWhiteSpace(rule.NameAr))
            throw new ArgumentException("Distribution rule code and Arabic name are required.", nameof(rule));
        if (!PayrollDistributionMethods.IsValid(rule.Method))
            throw new ArgumentException($"Distribution rule method '{rule.Method}' is not valid.", nameof(rule));
        await using var connection = await _factory.OpenAsync(ct);
        var existing = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM payroll_distribution_rules WHERE code = @Code
            """, new { rule.Code }, cancellationToken: ct));
        if (existing > 0)
            throw new ArgumentException($"Distribution rule code '{rule.Code}' already exists.", nameof(rule));
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_distribution_rules
                (id, code, name_ar, name_en, method, params, is_active, created_by, updated_by)
            VALUES (@Id, @Code, @NameAr, @NameEn, @Method, CAST(@Params AS jsonb), @IsActive,
                @CreatedBy, @CreatedBy)
            RETURNING id
            """, new
        {
            Id = rule.Id == Guid.Empty ? Guid.NewGuid() : rule.Id, rule.Code, rule.NameAr,
            rule.NameEn, rule.Method,
            Params = string.IsNullOrWhiteSpace(rule.Params) ? "{}" : rule.Params,
            rule.IsActive, rule.CreatedBy
        }, cancellationToken: ct));
    }

    public async Task UpdateDistributionRuleAsync(PayrollDistributionRule rule, CancellationToken ct = default)
    {
        if (rule.Id == Guid.Empty)
            throw new ArgumentException("Distribution rule id is required.", nameof(rule));
        if (string.IsNullOrWhiteSpace(rule.NameAr))
            throw new ArgumentException("Distribution rule Arabic name is required.", nameof(rule));
        if (!PayrollDistributionMethods.IsValid(rule.Method))
            throw new ArgumentException($"Distribution rule method '{rule.Method}' is not valid.", nameof(rule));
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_distribution_rules
            SET name_ar = @NameAr, name_en = @NameEn, method = @Method,
                params = CAST(@Params AS jsonb), is_active = @IsActive,
                version = version + 1, updated_by = @UpdatedBy, updated_at = now()
            WHERE id = @Id
            """, new
        {
            rule.Id, rule.NameAr, rule.NameEn, rule.Method,
            Params = string.IsNullOrWhiteSpace(rule.Params) ? "{}" : rule.Params,
            rule.IsActive, rule.UpdatedBy
        }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task SetDistributionRuleActiveAsync(Guid ruleId, bool isActive, Guid? updatedBy = null,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_distribution_rules
            SET is_active = @isActive, version = version + 1,
                updated_by = @updatedBy, updated_at = now()
            WHERE id = @ruleId
            """, new { ruleId, isActive, updatedBy }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task<PayrollSourceSnapshot?> FindSourceSnapshotAsync(Guid dataSourceId,
        DateOnly periodFrom, DateOnly periodTo, string? sourceReference, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollSourceSnapshot>(new CommandDefinition("""
            SELECT id AS Id, data_source_id AS DataSourceId, cutoff_at AS CutoffAt,
                   period_from AS PeriodFrom, period_to AS PeriodTo,
                   source_reference AS SourceReference, created_at AS CreatedAt
            FROM payroll_source_snapshots
            WHERE data_source_id = @dataSourceId AND period_from = @periodFrom
              AND period_to = @periodTo
              AND (@sourceReference IS NULL OR source_reference = @sourceReference)
            ORDER BY created_at DESC LIMIT 1
            """, new { dataSourceId, periodFrom, periodTo, sourceReference }, cancellationToken: ct));
    }
}
