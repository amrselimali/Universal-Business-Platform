using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollStatutoryRepository — حالات التأمين الصحي الشامل.</summary>
public sealed partial class PayrollStatutoryRepository
{
    public async Task<PayrollComprehensiveHealthStatus?> GetComprehensiveHealthStatusAsync(string code,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollComprehensiveHealthStatus>(
            new CommandDefinition("""
                SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                       is_subject AS IsSubject, health_rule_code AS HealthRuleCode,
                       is_active AS IsActive, notes AS Notes, version AS Version
                FROM payroll_comprehensive_health_statuses WHERE code = @code LIMIT 1
                """, new { code = code.Trim() }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollComprehensiveHealthStatus>> ListComprehensiveHealthStatusesAsync(
        bool includeInactive = false, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollComprehensiveHealthStatus>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   is_subject AS IsSubject, health_rule_code AS HealthRuleCode,
                   is_active AS IsActive, notes AS Notes, version AS Version
            FROM payroll_comprehensive_health_statuses
            WHERE (@includeInactive OR is_active)
            ORDER BY code
            """, new { includeInactive }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> SaveComprehensiveHealthStatusAsync(PayrollComprehensiveHealthStatus status,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(status.Code))
            throw new ArgumentException("Comprehensive health status code is required.", nameof(status));
        if (string.IsNullOrWhiteSpace(status.NameAr))
            throw new ArgumentException("Comprehensive health status name is required.", nameof(status));
        if (!string.IsNullOrWhiteSpace(status.HealthRuleCode)
            && !await HealthRuleCodeExistsAsync(status.HealthRuleCode.Trim(), ct))
            throw new ArgumentException(
                $"Health insurance rule '{status.HealthRuleCode}' does not exist.", nameof(status));

        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_comprehensive_health_statuses
                (id, code, name_ar, name_en, is_subject, health_rule_code, is_active, notes)
            VALUES (@Id, @Code, @NameAr, @NameEn, @IsSubject, @HealthRuleCode, @IsActive, @Notes)
            ON CONFLICT (code) DO UPDATE SET
                name_ar = EXCLUDED.name_ar, name_en = EXCLUDED.name_en,
                is_subject = EXCLUDED.is_subject, health_rule_code = EXCLUDED.health_rule_code,
                is_active = EXCLUDED.is_active, notes = EXCLUDED.notes, updated_at = now(),
                version = payroll_comprehensive_health_statuses.version + 1
            RETURNING id
            """, new
        {
            Id = status.Id == Guid.Empty ? Guid.NewGuid() : status.Id,
            Code = status.Code.Trim(), status.NameAr, status.NameEn,
            status.IsSubject,
            HealthRuleCode = status.HealthRuleCode?.Trim(),
            status.IsActive, status.Notes
        }, cancellationToken: ct));
    }

    private async Task<bool> HealthRuleCodeExistsAsync(string code, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM payroll_health_insurance_rules WHERE code = @code)",
            new { code }, cancellationToken: ct));
    }

    public async Task<int> CountEmployeesByComprehensiveHealthStatusAsync(string code,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT count(*) FROM payroll_employee_profiles p JOIN employees e ON e.id = p.employee_id " +
            "WHERE p.comprehensive_health_status_code = @code AND (@canViewSenior OR NOT e.is_senior_management)",
            new { code, canViewSenior = CanViewSenior }, cancellationToken: ct));
    }

    public async Task<PayrollHealthInsuranceRule?> GetHealthInsuranceRuleByCodeAsync(string code,
        DateOnly asOf, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollHealthInsuranceRule>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                   basis_expression AS BasisExpression, employee_rate AS EmployeeRate,
                   employer_rate AS EmployerRate, is_approved AS IsApproved
            FROM payroll_health_insurance_rules
            WHERE code = @code AND effective_from <= @asOf
              AND (effective_to IS NULL OR effective_to >= @asOf)
            ORDER BY is_approved DESC, effective_from DESC
            LIMIT 1
            """, new { code = code.Trim(), asOf }, cancellationToken: ct));
    }

    /// <summary>
    /// حلّ قاعدة التأمين الصحي الشامل لموظف: حالته الشاملة أولاً — غير خاضع ← بلا خصم
    /// (تغلب على الحالة التأمينية العامة لأنها الإعداد المخصص لهذا التأمين)؛ كود
    /// قاعدة ← تلك القاعدة السارية في التاريخ (وإن لم تسْرِ فيقع على قاعدة التاريخ)؛
    /// بلا كود ← قاعدة التاريخ. بلا حالة شاملة: سلوك ما قبل الجدول تماماً.
    /// </summary>
    public async Task<(PayrollHealthInsuranceRule? Rule, bool Applicable)> ResolveEmployeeHealthAsync(
        PayrollEmployeeProfile? profile, PayrollHealthInsuranceRule? defaultRule, DateOnly asOf,
        CancellationToken ct = default)
    {
        var code = profile?.ComprehensiveHealthStatusCode?.Trim();
        if (!string.IsNullOrWhiteSpace(code))
        {
            var status = await GetComprehensiveHealthStatusAsync(code, ct);
            if (status is not null)
            {
                if (!status.IsSubject) return (null, false);
                if (!string.IsNullOrWhiteSpace(status.HealthRuleCode))
                {
                    var rule = await GetHealthInsuranceRuleByCodeAsync(status.HealthRuleCode.Trim(), asOf, ct);
                    if (rule is not null) return (rule, true);
                }
                return (defaultRule, defaultRule is not null);
            }
        }
        var applicable = defaultRule is not null && await IsHealthSubjectAsync(profile, ct);
        return (applicable ? defaultRule : null, applicable);
    }
}
