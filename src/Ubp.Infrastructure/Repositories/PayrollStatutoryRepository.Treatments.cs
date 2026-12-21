using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollStatutoryRepository — المعاملات الضريبية والحالات التأمينية.</summary>
public sealed partial class PayrollStatutoryRepository
{
    public async Task<PayrollTaxPolicy?> GetTaxPolicyByCodeAsync(string code, DateOnly asOf,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var policy = await connection.QuerySingleOrDefaultAsync<PayrollTaxPolicy>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                   cumulative AS Cumulative, round_down_to_10 AS RoundDownTo10,
                   is_approved AS IsApproved, version AS Version
            FROM payroll_tax_policies
            WHERE code = @code AND effective_from <= @asOf
              AND (effective_to IS NULL OR effective_to >= @asOf)
            ORDER BY is_approved DESC, effective_from DESC
            LIMIT 1
            """, new { code, asOf }, cancellationToken: ct));
        if (policy is null) return null;
        policy.Brackets = await ListTaxBracketsAsync(policy.Id, ct);
        return policy.Brackets.Count > 0 ? policy : null;
    }

    public async Task<PayrollTaxTreatment?> GetTaxTreatmentAsync(string code, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollTaxTreatment>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   calculation_method AS CalculationMethod, tax_policy_code AS TaxPolicyCode,
                   flat_rate AS FlatRate, personal_exemption_eligible AS PersonalExemptionEligible,
                   is_active AS IsActive, notes AS Notes, version AS Version
            FROM payroll_tax_treatments WHERE code = @code LIMIT 1
            """, new { code = code.Trim() }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollTaxTreatment>> ListTaxTreatmentsAsync(
        bool includeInactive = false, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxTreatment>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   calculation_method AS CalculationMethod, tax_policy_code AS TaxPolicyCode,
                   flat_rate AS FlatRate, personal_exemption_eligible AS PersonalExemptionEligible,
                   is_active AS IsActive, notes AS Notes, version AS Version
            FROM payroll_tax_treatments
            WHERE (@includeInactive OR is_active)
            ORDER BY code
            """, new { includeInactive }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> SaveTaxTreatmentAsync(PayrollTaxTreatment treatment,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(treatment.Code))
            throw new ArgumentException("Tax treatment code is required.", nameof(treatment));
        if (string.IsNullOrWhiteSpace(treatment.NameAr))
            throw new ArgumentException("Tax treatment name is required.", nameof(treatment));
        if (!PayrollTaxTreatmentMethods.IsValid(treatment.CalculationMethod))
            throw new ArgumentException("Unknown tax treatment calculation method.", nameof(treatment));
        if (treatment.CalculationMethod == PayrollTaxTreatmentMethods.Brackets
            && string.IsNullOrWhiteSpace(treatment.TaxPolicyCode))
            throw new ArgumentException(
                "A tax policy code is required for the brackets method.", nameof(treatment));
        if (treatment.CalculationMethod == PayrollTaxTreatmentMethods.Flat
            && treatment.FlatRate is null or <= 0 or > 1)
            throw new ArgumentException(
                "A flat rate between 0 and 1 is required for the flat method.", nameof(treatment));
        if (treatment.CalculationMethod == PayrollTaxTreatmentMethods.Brackets)
        {
            var policyExists = await GetTaxPolicyByCodeAsync(treatment.TaxPolicyCode!.Trim(),
                DateOnly.FromDateTime(DateTime.UtcNow), ct) is not null
                || await PolicyCodeExistsAsync(treatment.TaxPolicyCode.Trim(), ct);
            if (!policyExists)
                throw new ArgumentException(
                    $"Tax policy '{treatment.TaxPolicyCode}' does not exist.", nameof(treatment));
        }

        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_tax_treatments
                (id, code, name_ar, name_en, calculation_method, tax_policy_code, flat_rate,
                 personal_exemption_eligible, is_active, notes)
            VALUES (@Id, @Code, @NameAr, @NameEn, @CalculationMethod, @TaxPolicyCode, @FlatRate,
                    @PersonalExemptionEligible, @IsActive, @Notes)
            ON CONFLICT (code) DO UPDATE SET
                name_ar = EXCLUDED.name_ar, name_en = EXCLUDED.name_en,
                calculation_method = EXCLUDED.calculation_method,
                tax_policy_code = EXCLUDED.tax_policy_code, flat_rate = EXCLUDED.flat_rate,
                personal_exemption_eligible = EXCLUDED.personal_exemption_eligible,
                is_active = EXCLUDED.is_active, notes = EXCLUDED.notes,
                updated_at = now(), version = payroll_tax_treatments.version + 1
            RETURNING id
            """, new
        {
            Id = treatment.Id == Guid.Empty ? Guid.NewGuid() : treatment.Id,
            Code = treatment.Code.Trim(), treatment.NameAr, treatment.NameEn,
            treatment.CalculationMethod,
            TaxPolicyCode = treatment.TaxPolicyCode?.Trim(), treatment.FlatRate,
            treatment.PersonalExemptionEligible, treatment.IsActive, treatment.Notes
        }, cancellationToken: ct));
    }

    private async Task<bool> PolicyCodeExistsAsync(string code, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM payroll_tax_policies WHERE code = @code)",
            new { code }, cancellationToken: ct));
    }

    public async Task<int> CountEmployeesByTaxTreatmentAsync(string code, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT count(*) FROM payroll_employee_profiles p JOIN employees e ON e.id = p.employee_id " +
            "WHERE p.tax_treatment_code = @code AND (@canViewSenior OR NOT e.is_senior_management)",
            new { code, canViewSenior = CanViewSenior }, cancellationToken: ct));
    }

    public async Task<PayrollInsuranceStatus?> GetInsuranceStatusAsync(string code,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollInsuranceStatus>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   is_insured AS IsInsured, is_active AS IsActive, notes AS Notes, version AS Version
            FROM payroll_insurance_statuses WHERE code = @code LIMIT 1
            """, new { code = code.Trim() }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollInsuranceStatus>> ListInsuranceStatusesAsync(
        bool includeInactive = false, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollInsuranceStatus>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   is_insured AS IsInsured, is_active AS IsActive, notes AS Notes, version AS Version
            FROM payroll_insurance_statuses
            WHERE (@includeInactive OR is_active)
            ORDER BY code
            """, new { includeInactive }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> SaveInsuranceStatusAsync(PayrollInsuranceStatus status,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(status.Code))
            throw new ArgumentException("Insurance status code is required.", nameof(status));
        if (string.IsNullOrWhiteSpace(status.NameAr))
            throw new ArgumentException("Insurance status name is required.", nameof(status));

        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_insurance_statuses
                (id, code, name_ar, name_en, is_insured, is_active, notes)
            VALUES (@Id, @Code, @NameAr, @NameEn, @IsInsured, @IsActive, @Notes)
            ON CONFLICT (code) DO UPDATE SET
                name_ar = EXCLUDED.name_ar, name_en = EXCLUDED.name_en,
                is_insured = EXCLUDED.is_insured, is_active = EXCLUDED.is_active,
                notes = EXCLUDED.notes, updated_at = now(),
                version = payroll_insurance_statuses.version + 1
            RETURNING id
            """, new
        {
            Id = status.Id == Guid.Empty ? Guid.NewGuid() : status.Id,
            Code = status.Code.Trim(), status.NameAr, status.NameEn,
            status.IsInsured, status.IsActive, status.Notes
        }, cancellationToken: ct));
    }

    public async Task<int> CountEmployeesByInsuranceStatusAsync(string code, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT count(*) FROM payroll_employee_profiles p JOIN employees e ON e.id = p.employee_id " +
            "WHERE p.insurance_status_code = @code AND (@canViewSenior OR NOT e.is_senior_management)",
            new { code, canViewSenior = CanViewSenior }, cancellationToken: ct));
    }

    /// <summary>
    /// خضوع التأمين الصحي: جدول الحالات أولاً؛ الكود غير الموجود يقع على الأكواد
    /// الإنجليزية القديمة (NOT_INSURED/EXEMPT/NONE/NO) ثم على الخضوع (سلوك ما قبل الجدول).
    /// </summary>
    public async Task<bool> IsHealthSubjectAsync(PayrollEmployeeProfile? profile,
        CancellationToken ct = default)
    {
        if (profile is null) return false;
        var code = profile.InsuranceStatusCode?.Trim();
        if (!string.IsNullOrWhiteSpace(code))
        {
            var status = await GetInsuranceStatusAsync(code, ct);
            if (status is not null) return status.IsInsured;
            if (code.ToUpperInvariant() is "NOT_INSURED" or "EXEMPT" or "NONE" or "NO") return false;
        }
        return true;
    }

    public async Task SetTaxExemptionPersonalAsync(Guid exemptionId, bool isPersonal,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE payroll_tax_exemptions SET is_personal_exemption = @isPersonal WHERE id = @id",
            new { id = exemptionId, isPersonal }, cancellationToken: ct));
    }
}
