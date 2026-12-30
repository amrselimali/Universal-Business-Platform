using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;
using Ubp.Core.Contracts;
using Ubp.Core.Security;

namespace Ubp.Infrastructure.Repositories;

public interface IPayrollFoundationRepository
{
    Task<PayrollEmployeeProfile?> GetProfileAsync(Guid employeeId, CancellationToken ct = default);
    Task<PayrollEmployeeProfile?> SaveProfileAsync(Guid employeeId, PayrollEmployeeProfileInput input, CancellationToken ct = default);
    /// <summary>حفظ/مسح الكود اليدوي لترتيب الموظف (0289) على employees.</summary>
    Task UpdateManualSortCodeAsync(Guid employeeId, string? manualSortCode, CancellationToken ct = default);
    /// <summary>تصنيفات صرف المرتبات (0377) وربط الموظف بها — فلترة فقط.</summary>
    Task<IReadOnlyList<PayrollPaymentCategory>> ListPaymentCategoriesAsync(CancellationToken ct = default);
    Task<Guid> SavePaymentCategoryAsync(PayrollPaymentCategory category, CancellationToken ct = default);
    Task<Guid?> GetEmployeePaymentCategoryAsync(Guid employeeId, CancellationToken ct = default);
    Task SetEmployeePaymentCategoryAsync(Guid employeeId, Guid? categoryId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollEmployeeContract>> ListContractsAsync(Guid employeeId, CancellationToken ct = default);
    Task<Guid> AddContractAsync(PayrollEmployeeContract contract, Guid? userId, CancellationToken ct = default);

    /// <summary>قائمة موظفي المرتبات مع بياناتهم الأساسية وحالة الملف (مفلترة بالحالة والبحث).</summary>
    Task<IReadOnlyList<PayrollEmployeeProfileRow>> ListProfilesAsync(string? status, string? search,
        CancellationToken ct = default);
    Task<PayrollEmployeeProfileRow?> GetProfileRowAsync(Guid employeeId, CancellationToken ct = default);
    /// <summary>
    /// سجلات نشطة أخرى بنفس الرقم القومي (0269) — للتحذير الناعم عند الحفظ:
    /// نفس الشخص بسجلين يشتركان في التراكمي الضريبي. تُعاد الصفوف المطابقة
    /// (بلا السجل المستثنى) مرتبة بالكود.
    /// </summary>
    Task<IReadOnlyList<PayrollEmployeeProfileRow>> ListNationalIdDuplicatesAsync(string nationalId,
        Guid excludeEmployeeId, CancellationToken ct = default);
    /// <summary>عدد موظفي المرتبات في كل مجموعة (البند 6: عضوية المجموعة في جدول
    /// المجموعات) — مفتاحها معرّف المجموعة، والمجموعات بلا أعضاء غائبة منها.</summary>
    Task<IReadOnlyDictionary<Guid, int>> ListGroupMemberCountsAsync(CancellationToken ct = default);
    /// <summary>ينشئ ملف مرتب بحالة مبدئي إن لم يكن موجوداً (تسجيل مبدئي بلا قيود إضافية).</summary>
    Task EnsureProfileAsync(Guid employeeId, CancellationToken ct = default);
    Task<bool> UpdateProfileStatusAsync(Guid employeeId, string status, CancellationToken ct = default);
    /// <summary>تحديث حالة ملف المرتب داخل اتصال/معاملة خارجية — ليتحد إنهاء الخدمة
    /// مع اعتماد التسوية في معاملة واحدة (البند 5)؛ upsert ينشئ الملف إن لم يكن
    /// موجوداً، ويثبّت تاريخ انتهاء الخدمة على الملف عند تمريره.</summary>
    Task<bool> UpdateProfileStatusAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction tx, Guid employeeId, string status, DateOnly? serviceEndDate,
        CancellationToken ct = default);
    /// <summary>توزيعات مراكز التكلفة للموظف (employee_cost_centers).</summary>
    Task<IReadOnlyList<PayrollCostCenterAllocation>> ListCostCenterAllocationsAsync(Guid employeeId,
        CancellationToken ct = default);
    /// <summary>إغلاق التوزيعات السارية وإضافة توزيعات جديدة (تاريخ السريان يُحدَّد صراحةً).</summary>
    Task<int> ReplaceCostCenterAllocationsAsync(Guid employeeId,
        IReadOnlyCollection<PayrollCostCenterAllocation> allocations, CancellationToken ct = default);
    /// <summary>إعدادات صرف الموظف (employee_payment_settings).</summary>
    Task<IReadOnlyList<PayrollPaymentSetting>> ListPaymentSettingsAsync(Guid employeeId,
        CancellationToken ct = default);
    Task<int> ReplacePaymentSettingsAsync(Guid employeeId,
        IReadOnlyCollection<PayrollPaymentSetting> settings, CancellationToken ct = default);
    /// <summary>كل إعدادات السداد للموظف بما فيها المنتهية — لشاشة الإدارة (0309).</summary>
    Task<IReadOnlyList<PayrollPaymentSetting>> ListAllPaymentSettingsAsync(Guid employeeId,
        CancellationToken ct = default);
    /// <summary>حفظ سطر إعداد سداد واحد (إضافة أو تعديل بالمُعرِّف) وإرجاع مُعرِّفه.</summary>
    Task<Guid> SavePaymentSettingAsync(PayrollPaymentSetting setting, CancellationToken ct = default);
    /// <summary>حذف سطر إعداد سداد وإرجاع مُعرِّف الموظف (للتدقيق) أو null إن لم يوجد.</summary>
    Task<Guid?> DeletePaymentSettingAsync(Guid id, CancellationToken ct = default);
    /// <summary>الإعدادات السارية لعدة موظفين في تاريخ معيّن (تعبئة خطة السداد وملف البنك).</summary>
    Task<IReadOnlyList<PayrollPaymentSetting>> ListPaymentSettingsForEmployeesAsync(
        IReadOnlyCollection<Guid> employeeIds, DateOnly asOf, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollEmployeeFieldSetting>> ListFieldSettingsAsync(Guid? companyId,
        CancellationToken ct = default);
    Task<Guid> UpsertFieldSettingAsync(PayrollEmployeeFieldSetting setting, CancellationToken ct = default);
}

public sealed partial class PayrollFoundationRepository : IPayrollFoundationRepository, IPayrollGroupsQuery
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;

    public PayrollFoundationRepository(IDbConnectionFactory factory,
        SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    public async Task<PayrollEmployeeProfile?> GetProfileAsync(Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollEmployeeProfile>(new CommandDefinition("""
            SELECT employee_id AS EmployeeId, status AS Status, payroll_group_id AS PayrollGroupId,
                national_id AS NationalId,
                passport_number AS PassportNumber, insurance_number AS InsuranceNumber,
                tax_treatment_code AS TaxTreatmentCode, insurance_status_code AS InsuranceStatusCode,
                comprehensive_health_status_code AS ComprehensiveHealthStatusCode,
                tax_treatment_effective_from AS TaxTreatmentEffectiveFrom,
                nationality_code AS NationalityCode, work_permit_status AS WorkPermitStatus,
                service_end_date AS ServiceEndDate, working_hours_per_month AS WorkingHoursPerMonth,
                hourly_rate AS HourlyRate, lateness_grace_minutes AS LatenessGraceMinutes,
                time_management_enabled AS TimeManagementEnabled, salary_suspended AS SalarySuspended,
                non_working_wives AS NonWorkingWives, dependents AS Dependents, version AS Version
            FROM payroll_employee_profiles WHERE employee_id = @employeeId
            """, new { employeeId }, cancellationToken: ct));
    }

    public async Task<PayrollEmployeeProfile?> SaveProfileAsync(Guid employeeId,
        PayrollEmployeeProfileInput input, CancellationToken ct = default)
    {
        if (input.Status is not (PayrollEmployeeStatuses.Draft or PayrollEmployeeStatuses.Incomplete
            or PayrollEmployeeStatuses.Approved or PayrollEmployeeStatuses.Suspended or PayrollEmployeeStatuses.Terminated))
            throw new ArgumentException("Unsupported payroll employee status.", nameof(input));
        if (input.HourlyRate is <= 0)
            throw new ArgumentOutOfRangeException(nameof(input),
                "سعر الساعة الصريح يجب أن يكون أكبر من صفر أو فارغاً (الاشتقاق القائم).");
        if (input.LatenessGraceMinutes is < 0)
            throw new ArgumentOutOfRangeException(nameof(input),
                "سماح التأخير لا يكون سالباً.");
        if (input.NonWorkingWives < 0 || input.Dependents < 0)
            throw new ArgumentOutOfRangeException(nameof(input), "Dependent counts cannot be negative.");

        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_employee_profiles
                (employee_id, status, payroll_group_id, national_id, passport_number, insurance_number,
                 tax_treatment_code, tax_treatment_effective_from, insurance_status_code,
                 comprehensive_health_status_code,
                 nationality_code, work_permit_status,
                 service_end_date, working_hours_per_month, hourly_rate, lateness_grace_minutes,
                 time_management_enabled,
                 salary_suspended, non_working_wives, dependents)
            VALUES (@employeeId, @Status, @PayrollGroupId, @NationalId, @PassportNumber, @InsuranceNumber,
                @TaxTreatmentCode, @TaxTreatmentEffectiveFrom, @InsuranceStatusCode,
                @ComprehensiveHealthStatusCode, @NationalityCode,
                @WorkPermitStatus,
                @ServiceEndDate, @WorkingHoursPerMonth, @HourlyRate, @LatenessGraceMinutes,
                @TimeManagementEnabled,
                @SalarySuspended, @NonWorkingWives, @Dependents)
            ON CONFLICT (employee_id) DO UPDATE SET
                status = EXCLUDED.status, payroll_group_id = EXCLUDED.payroll_group_id,
                national_id = EXCLUDED.national_id,
                passport_number = EXCLUDED.passport_number, insurance_number = EXCLUDED.insurance_number,
                tax_treatment_code = EXCLUDED.tax_treatment_code,
                tax_treatment_effective_from = EXCLUDED.tax_treatment_effective_from,
                insurance_status_code = EXCLUDED.insurance_status_code,
                comprehensive_health_status_code = EXCLUDED.comprehensive_health_status_code,
                nationality_code = EXCLUDED.nationality_code,
                work_permit_status = EXCLUDED.work_permit_status,
                service_end_date = EXCLUDED.service_end_date,
                working_hours_per_month = EXCLUDED.working_hours_per_month,
                hourly_rate = EXCLUDED.hourly_rate,
                lateness_grace_minutes = EXCLUDED.lateness_grace_minutes,
                time_management_enabled = EXCLUDED.time_management_enabled,
                salary_suspended = EXCLUDED.salary_suspended,
                non_working_wives = EXCLUDED.non_working_wives,
                dependents = EXCLUDED.dependents, version = payroll_employee_profiles.version + 1,
                updated_at = now()
            """, new
            {
                employeeId, input.Status, input.PayrollGroupId, input.NationalId, input.PassportNumber, input.InsuranceNumber,
                input.TaxTreatmentCode, input.TaxTreatmentEffectiveFrom, input.InsuranceStatusCode,
                input.ComprehensiveHealthStatusCode,
                input.NationalityCode,
                input.WorkPermitStatus, input.ServiceEndDate, input.WorkingHoursPerMonth,
                input.HourlyRate, input.LatenessGraceMinutes,
                input.TimeManagementEnabled, input.SalarySuspended, input.NonWorkingWives,
                input.Dependents
            }, cancellationToken: ct));
        return await GetProfileAsync(employeeId, ct);
    }

    public async Task<IReadOnlyList<PayrollEmployeeContract>> ListContractsAsync(Guid employeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollEmployeeContract>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, effective_from AS EffectiveFrom,
                effective_to AS EffectiveTo, currency_code AS CurrencyCode,
                gross_salary AS GrossSalary, insurable_salary AS InsurableSalary,
                is_approved AS IsApproved, version AS Version
            FROM employee_contracts WHERE employee_id = @employeeId
            ORDER BY effective_from DESC, id
            """, new { employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> AddContractAsync(PayrollEmployeeContract contract, Guid? userId,
        CancellationToken ct = default)
    {
        if (contract.GrossSalary < 0 || string.IsNullOrWhiteSpace(contract.CurrencyCode))
            throw new ArgumentException("Contract currency and non-negative salary are required.", nameof(contract));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO employee_contracts
                (id, employee_id, effective_from, effective_to, currency_code,
                 gross_salary, insurable_salary, is_approved, created_by)
            VALUES (@Id, @EmployeeId, @EffectiveFrom, @EffectiveTo, @CurrencyCode,
                @GrossSalary, @InsurableSalary, @IsApproved, @userId)
            RETURNING id
            """, new
            {
                contract.Id, contract.EmployeeId, contract.EffectiveFrom, contract.EffectiveTo,
                contract.CurrencyCode, contract.GrossSalary, contract.InsurableSalary,
                contract.IsApproved, userId
            }, cancellationToken: ct));
    }

    private const string ProfileRowColumns = """
        e.id AS EmployeeId, e.code AS Code, e.name_ar AS NameAr, e.phone AS Phone,
        e.hire_date AS HireDate, e.branch_id AS BranchId, b.name_ar AS BranchName,
        e.is_active AS IsActive,
        COALESCE(p.status, 'draft') AS Status,
        p.payroll_group_id AS PayrollGroupId, g.name_ar AS GroupName,
        p.national_id AS NationalId, p.passport_number AS PassportNumber,
        p.insurance_number AS InsuranceNumber, p.tax_treatment_code AS TaxTreatmentCode,
        p.tax_treatment_effective_from AS TaxTreatmentEffectiveFrom,
        p.insurance_status_code AS InsuranceStatusCode,
        p.comprehensive_health_status_code AS ComprehensiveHealthStatusCode,
        p.nationality_code AS NationalityCode,
        p.work_permit_status AS WorkPermitStatus, p.service_end_date AS ServiceEndDate,
        p.working_hours_per_month AS WorkingHoursPerMonth,
        p.hourly_rate AS HourlyRate, p.lateness_grace_minutes AS LatenessGraceMinutes,
        p.time_management_enabled AS TimeManagementEnabled,
        p.salary_suspended AS SalarySuspended, p.non_working_wives AS NonWorkingWives,
        p.dependents AS Dependents, COALESCE(p.version, 0) AS Version,
        (p.employee_id IS NOT NULL) AS HasProfile,
        e.manual_sort_code AS ManualSortCode
        """;

    public async Task<IReadOnlyList<PayrollEmployeeProfileRow>> ListProfilesAsync(string? status,
        string? search, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollEmployeeProfileRow>(new CommandDefinition($"""
            SELECT {ProfileRowColumns}
            FROM employees e
            LEFT JOIN payroll_employee_profiles p ON p.employee_id = e.id
            LEFT JOIN branches b ON b.id = e.branch_id
            LEFT JOIN payroll_groups g ON g.id = p.payroll_group_id
            WHERE e.is_active
              AND (@canViewSenior OR NOT e.is_senior_management)
              AND (@status IS NULL OR COALESCE(p.status, 'draft') = @status)
              AND (@search IS NULL OR e.code ILIKE @like OR e.name_ar ILIKE @like
                   OR COALESCE(e.phone, '') ILIKE @like)
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code
            LIMIT 500
            """, new
        {
            status = string.IsNullOrWhiteSpace(status) ? null : status,
            search = string.IsNullOrWhiteSpace(search) ? null : search,
            like = "%" + (search ?? "").Trim() + "%", canViewSenior = CanViewSenior
        }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<PayrollEmployeeProfileRow?> GetProfileRowAsync(Guid employeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollEmployeeProfileRow>(new CommandDefinition($"""
            SELECT {ProfileRowColumns}
            FROM employees e
            LEFT JOIN payroll_employee_profiles p ON p.employee_id = e.id
            LEFT JOIN branches b ON b.id = e.branch_id
            LEFT JOIN payroll_groups g ON g.id = p.payroll_group_id
            WHERE e.id = @employeeId AND (@canViewSenior OR NOT e.is_senior_management)
            """, new { employeeId, canViewSenior = CanViewSenior }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollEmployeeProfileRow>> ListNationalIdDuplicatesAsync(
        string nationalId, Guid excludeEmployeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollEmployeeProfileRow>(new CommandDefinition("""
            SELECT p.employee_id AS EmployeeId, e.code AS Code, e.name_ar AS NameAr,
                   p.national_id AS NationalId, e.is_active AS IsActive
            FROM payroll_employee_profiles p
            JOIN employees e ON e.id = p.employee_id
            WHERE p.national_id = @nationalId AND p.employee_id <> @excludeEmployeeId
              AND e.is_active AND (@canViewSenior OR NOT e.is_senior_management)
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code
            """, new { nationalId, excludeEmployeeId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyDictionary<Guid, int>> ListGroupMemberCountsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<(Guid GroupId, int Count)>(new CommandDefinition("""
            SELECT p.payroll_group_id AS GroupId, count(*) AS Count
            FROM payroll_employee_profiles p
            JOIN employees e ON e.id = p.employee_id
            WHERE p.payroll_group_id IS NOT NULL
              AND (@canViewSenior OR NOT e.is_senior_management)
            GROUP BY p.payroll_group_id
            """, new { canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToDictionary(r => r.GroupId, r => r.Count);
    }

    public async Task<bool> UpdateProfileStatusAsync(Guid employeeId, string status,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_employee_profiles
            SET status = @status, version = version + 1, updated_at = now()
            WHERE employee_id = @employeeId
            """, new { employeeId, status }, cancellationToken: ct)) == 1;
    }

    public async Task<bool> UpdateProfileStatusAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction tx, Guid employeeId, string status, DateOnly? serviceEndDate,
        CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_employee_profiles (employee_id, status, service_end_date)
            VALUES (@employeeId, @status, @serviceEndDate)
            ON CONFLICT (employee_id) DO UPDATE
            SET status = @status, version = payroll_employee_profiles.version + 1,
                updated_at = now(),
                service_end_date = COALESCE(@serviceEndDate, payroll_employee_profiles.service_end_date)
            """, new { employeeId, status, serviceEndDate }, tx, cancellationToken: ct)) == 1;

}
