using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// ملف موظف المرتبات: تسجيل مبدئي → استكمال بيانات → اعتماد للدخول في دورة المرتبات.
/// كل خطوة بصلاحية منفصلة، والبيانات الحساسة بصلاحية مستقلة، والاعتماد يمنع نقص أي حقل مطلوب
/// (بما فيها منع «مخفي ومطلوب» الممنوع أصلاً في الإعدادات).
/// </summary>
public sealed class PayrollEmployeeProfileService
{
    /// <summary>حقول حساسة لا تُعدَّل إلا بصلاحية SENSITIVE_EDIT منفصلة.</summary>
    private static readonly string[] SensitiveFields =
        { "national_id", "passport_number", "insurance_number", "tax_treatment_code" };

    /// <summary>حقول يحتاجها محرك الضريبة/التأمينات — لا يُعتمد ملف بدونها.</summary>
    private static readonly string[] EngineRequiredFields =
        { "tax_treatment_code", "insurance_status_code" };

    private readonly IPayrollFoundationRepository _foundation;
    private readonly IPayrollStatutoryRepository _statutory;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;
    private readonly ISettingsService _settings;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly IEmployeeRepository? _employees;
    private readonly SeniorVisibilityContext? _seniorContext;

    public PayrollEmployeeProfileService(IPayrollFoundationRepository foundation,
        IPayrollStatutoryRepository statutory, PermissionService permissions, PayrollAuditWriter audit,
        ISettingsService settings, SeniorVisibilityGuard? seniorGuard = null,
        IEmployeeRepository? employees = null, SeniorVisibilityContext? seniorContext = null)
    {
        _foundation = foundation;
        _statutory = statutory;
        _permissions = permissions;
        _audit = audit;
        _settings = settings;
        _seniorGuard = seniorGuard; _employees = employees; _seniorContext = seniorContext;
    }

    private Task EnsureNotHiddenAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct) => PayrollSeniorVisibility.EnsureNotHiddenAsync(
            _seniorGuard, _employees, actor, employeeId, ct);

    public Task<IReadOnlyList<PayrollEmployeeProfileRow>> ListAsync(string? status, string? search,
        CancellationToken ct = default) => _foundation.ListProfilesAsync(status, search, ct);

    /// <summary>
    /// سجلات نشطة أخرى بنفس الرقم القومي (0269) — تحذير ناعم فقط: الحفظ لا يُمنع،
    /// ونفس الشخص بسجلين يشتركان في التراكمي الضريبي.
    /// </summary>
    public Task<IReadOnlyList<PayrollEmployeeProfileRow>> FindNationalIdDuplicatesAsync(
        string? nationalId, Guid excludeEmployeeId, CancellationToken ct = default)
    {
        var nid = string.IsNullOrWhiteSpace(nationalId) ? null : nationalId.Trim();
        return nid is null
            ? Task.FromResult<IReadOnlyList<PayrollEmployeeProfileRow>>(
                Array.Empty<PayrollEmployeeProfileRow>())
            : _foundation.ListNationalIdDuplicatesAsync(nid, excludeEmployeeId, ct);
    }

    public Task<PayrollEmployeeProfileRow?> GetAsync(Guid employeeId, CancellationToken ct = default) =>
        _foundation.GetProfileRowAsync(employeeId, ct);

    /// <summary>تسجيل مبدئي: ينشئ ملفاً بحالة مبدئي بلا أي قيود إضافية على بيانات الموظف.</summary>
    public async Task RegisterAsync(Guid employeeId, ActorContext actor, CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Register, ct);
        await EnsureNotHiddenAsync(actor, employeeId, ct);
        await _foundation.EnsureProfileAsync(employeeId, ct);
        await _audit.WriteAsync(actor, "payroll_employee_profiles", employeeId.ToString(), "REGISTER",
            null, new { status = PayrollEmployeeStatuses.Draft }, ct);
    }

    /// <summary>استكمال/حفظ بيانات ملف المرتب مع فصل صلاحية البيانات الحساسة.</summary>
    public async Task<PayrollEmployeeProfileRow> SaveAsync(Guid employeeId,
        PayrollEmployeeProfileInput input, ActorContext actor, CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.CompleteData, ct);
        await PayrollSeniorVisibility.ResolveAsync(_seniorGuard, _seniorContext, actor, ct);
        await EnsureNotHiddenAsync(actor, employeeId, ct);
        var current = await _foundation.GetProfileRowAsync(employeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_employee_not_registered");
        if (await TouchesSensitiveAsync(current, input, ct))
            await EnsureAsync(actor, ActionCodes.SensitiveEdit, ct);
        if (input.Status is PayrollEmployeeStatuses.Approved or PayrollEmployeeStatuses.Suspended
            or PayrollEmployeeStatuses.Terminated)
            await EnsureAsync(actor, ActionCodes.Approve, ct);

        var nextStatus = input.Status == PayrollEmployeeStatuses.Draft
            ? PayrollEmployeeStatuses.Incomplete
            : input.Status;
        if (nextStatus == PayrollEmployeeStatuses.Approved)
            throw new ValidationAppException("validation.payroll_employee_use_approve");
        input.Status = nextStatus;

        // الكود اليدوي نصي (0320): حروف وأرقام مثل E16، والفارغ = بلا كود.
        input.ManualSortCode = string.IsNullOrWhiteSpace(input.ManualSortCode)
            ? null : input.ManualSortCode.Trim();
        if (input.ManualSortCode is { Length: > 50 })
            throw new ValidationAppException("validation.manual_sort_code_too_long");

        await ValidateClassificationCodesAsync(input, ct);

        // تاريخ سريان المعاملة: عند تغيير المعاملة يُسجَّل (اليوم إن لم يُدخل تاريخ)؛
        // بلا تغيير تبقى القيمة المخزنة؛ وبلا معاملة يُمسح التاريخ. الرصيد التراكمي
        // نفسه يبدأ من صفر تحت المعاملة الجديدة بمفتاحه (موظف + فترة + معاملة/سياسة).
        if (string.IsNullOrWhiteSpace(input.TaxTreatmentCode))
            input.TaxTreatmentEffectiveFrom = null;
        else if (!string.Equals(current.TaxTreatmentCode, input.TaxTreatmentCode,
                     StringComparison.Ordinal))
            input.TaxTreatmentEffectiveFrom ??= DateOnly.FromDateTime(DateTime.UtcNow);
        else if (input.TaxTreatmentEffectiveFrom is null)
            input.TaxTreatmentEffectiveFrom = current.TaxTreatmentEffectiveFrom;

        await _foundation.EnsureProfileAsync(employeeId, ct);
        await _foundation.SaveProfileAsync(employeeId, input, ct);
        // الكود اليدوي (0289) على employees: يُحفظ/يُمسح من هنا فقط حتى
        // لا يمسحه نسخ الإعدادات الذي يكتب الملف مباشرة.
        await _foundation.UpdateManualSortCodeAsync(employeeId, input.ManualSortCode, ct);
        await _audit.WriteAsync(actor, "payroll_employee_profiles", employeeId.ToString(), "UPDATE",
            new { status = current.Status }, new { status = nextStatus }, ct);
        return await _foundation.GetProfileRowAsync(employeeId, ct)
               ?? throw new ValidationAppException("validation.payroll_employee_not_registered");
    }

    /// <summary>
    /// تحقق الأكواد المختارة عند الحفظ: المعاملة والحالة التأمينية وحالة التأمين الصحي
    /// الشامل يجب أن تكون موجودة في جداولها، والجنسية مصرية (EG) أو غير مصرية (NON_EG) — رفض صريح برسالة واضحة.
    /// الأكواد النصية الحرة القديمة المخزنة لا تُعاد كتابتها صامتاً: تُرفض هنا فيُطلب
    /// من المستخدم اختيار قيمة صحيحة من الشاشة قبل الحفظ.
    /// </summary>
    private async Task ValidateClassificationCodesAsync(PayrollEmployeeProfileInput input,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(input.TaxTreatmentCode)
            && await _statutory.GetTaxTreatmentAsync(input.TaxTreatmentCode.Trim(), ct) is null)
            throw new ValidationAppException("validation.payroll_tax_treatment_unknown",
                new Dictionary<string, string> { ["code"] = input.TaxTreatmentCode.Trim() });
        if (!string.IsNullOrWhiteSpace(input.InsuranceStatusCode)
            && await _statutory.GetInsuranceStatusAsync(input.InsuranceStatusCode.Trim(), ct) is null)
            throw new ValidationAppException("validation.payroll_insurance_status_unknown",
                new Dictionary<string, string> { ["code"] = input.InsuranceStatusCode.Trim() });
        if (!string.IsNullOrWhiteSpace(input.ComprehensiveHealthStatusCode)
            && await _statutory.GetComprehensiveHealthStatusAsync(
                input.ComprehensiveHealthStatusCode.Trim(), ct) is null)
            throw new ValidationAppException("validation.payroll_comprehensive_health_status_unknown",
                new Dictionary<string, string> { ["code"] = input.ComprehensiveHealthStatusCode.Trim() });
        if (!string.IsNullOrWhiteSpace(input.NationalityCode)
            && !PayrollNationalityCodes.IsValid(input.NationalityCode.Trim()))
            throw new ValidationAppException("validation.payroll_nationality_unknown",
                new Dictionary<string, string> { ["code"] = input.NationalityCode.Trim() });
    }

    private async Task<bool> TouchesSensitiveAsync(PayrollEmployeeProfileRow current,
        PayrollEmployeeProfileInput input, CancellationToken ct)
    {
        await Task.CompletedTask;
        var pairs = new Dictionary<string, (string? Before, string? After)>(StringComparer.OrdinalIgnoreCase)
        {
            ["national_id"] = (current.NationalId, input.NationalId),
            ["passport_number"] = (current.PassportNumber, input.PassportNumber),
            ["insurance_number"] = (current.InsuranceNumber, input.InsuranceNumber),
            ["tax_treatment_code"] = (current.TaxTreatmentCode, input.TaxTreatmentCode)
        };
        return pairs.Any(p => !string.Equals(p.Value.Before, p.Value.After, StringComparison.Ordinal));
    }

    private async Task EnsureAsync(ActorContext actor, string action, CancellationToken ct)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollEmployees, action, ct))
            throw new ForbiddenException();
    }

    /// <summary>اعتماد الملف لدخول دورة المرتبات — يمنع النقص في أي حقل مطلوب ساري.</summary>
    public async Task<PayrollEmployeeProfileRow> ApproveAsync(Guid employeeId, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Approve, ct);
        await PayrollSeniorVisibility.ResolveAsync(_seniorGuard, _seniorContext, actor, ct);
        await EnsureNotHiddenAsync(actor, employeeId, ct);
        var row = await _foundation.GetProfileRowAsync(employeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_employee_not_registered");
        if (row.Status == PayrollEmployeeStatuses.Terminated)
            throw new ValidationAppException("validation.payroll_employee_terminated");

        var settings = await _foundation.ListFieldSettingsAsync(null, ct);
        // (0268) مفاتيح الخضوع: الحقل المخفي لا يمنع الاعتماد — المعاملة الضريبية
        // تُتخطى عند إطفاء الضريبة، والحالة التأمينية عند إطفاء التأمينات.
        var appSettings = await _settings.GetAsync(ct);
        var missing = MissingRequiredFields(row, settings, DateOnly.FromDateTime(DateTime.UtcNow),
            appSettings.SubjectToPayrollTax, appSettings.SubjectToSocialInsurance);
        if (missing.Count > 0)
            throw new ValidationAppException("validation.payroll_employee_missing_fields",
                new Dictionary<string, string> { ["fields"] = string.Join("، ", missing) });

        if (!await _foundation.UpdateProfileStatusAsync(employeeId, PayrollEmployeeStatuses.Approved, ct))
            throw new ValidationAppException("validation.payroll_employee_not_registered");

        await _audit.WriteAsync(actor, "payroll_employee_profiles", employeeId.ToString(), "APPROVE",
            new { status = row.Status }, new { status = PayrollEmployeeStatuses.Approved }, ct);
        return (await _foundation.GetProfileRowAsync(employeeId, ct))!;
    }

    /// <summary>تغيير الحالة (إيقاف مؤقت / إنهاء خدمة / إعادة لتحت الاستكمال) بصلاحية اعتماد.</summary>
    public async Task SetStatusAsync(Guid employeeId, string status, ActorContext actor,
        CancellationToken ct = default)
    {
        if (status is not (PayrollEmployeeStatuses.Suspended or PayrollEmployeeStatuses.Terminated
            or PayrollEmployeeStatuses.Incomplete))
            throw new ValidationAppException("validation.payroll_employee_status_invalid");
        await EnsureAsync(actor, ActionCodes.Approve, ct);
        await EnsureNotHiddenAsync(actor, employeeId, ct);
        if (!await _foundation.UpdateProfileStatusAsync(employeeId, status, ct))
            throw new ValidationAppException("validation.payroll_employee_not_registered");
        await _audit.WriteAsync(actor, "payroll_employee_profiles", employeeId.ToString(), "UPDATE",
            null, new { status }, ct);
    }

    public async Task<IReadOnlyList<PayrollEmployeeFieldSetting>> GetFieldSettingsAsync(
        Guid? companyId, ActorContext actor, CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.FieldsManage, ct);
        return await _foundation.ListFieldSettingsAsync(companyId, ct);
    }

    public async Task<Guid> SaveFieldSettingAsync(PayrollEmployeeFieldSetting setting, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.FieldsManage, ct);
        if (!setting.IsVisible && setting.IsRequired)
            throw new ValidationAppException("validation.employee_field_hidden_required");
        var id = await _foundation.UpsertFieldSettingAsync(setting, ct);
        await _audit.WriteAsync(actor, "payroll_employee_fields", id.ToString(), "UPDATE", null, new
        {
            setting.FieldCode, setting.IsVisible, setting.IsRequired,
            setting.EffectiveFrom, setting.EffectiveTo
        }, ct);
        return id;
    }

    /// <summary>
    /// الحقول الناقصة المانعة للاعتماد: الحقول المطلوبة السارية من الإعدادات + حقول المحركات
    /// (المعاملة الضريبية والحالة التأمينية). دالة نقية قابلة للاختبار.
    /// (0268) الحقل المخفي بمفتاح الخضوع لا يمنع الاعتماد: subjectToTax=false تُسقط
    /// tax_treatment_code، وsubjectToInsurance=false تُسقط insurance_status_code.
    /// </summary>
    public static IReadOnlyList<string> MissingRequiredFields(PayrollEmployeeProfileRow row,
        IEnumerable<PayrollEmployeeFieldSetting> settings, DateOnly asOf,
        bool subjectToTax = true, bool subjectToInsurance = true)
    {
        var missing = new List<string>();
        var required = settings
            .Where(s => s.IsRequired && s.IsVisible)
            .Where(s => s.EffectiveFrom <= asOf && (s.EffectiveTo is null || s.EffectiveTo >= asOf))
            .Select(s => s.FieldCode)
            .Concat(EngineRequiredFields)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => (subjectToTax
                    || !string.Equals(f, "tax_treatment_code", StringComparison.OrdinalIgnoreCase))
                && (subjectToInsurance
                    || !string.Equals(f, "insurance_status_code", StringComparison.OrdinalIgnoreCase)));

        foreach (var field in required)
        {
            var value = field.ToLowerInvariant() switch
            {
                "national_id" => row.NationalId,
                "passport_number" => row.PassportNumber,
                "insurance_number" => row.InsuranceNumber,
                "tax_treatment_code" => row.TaxTreatmentCode,
                "insurance_status_code" => row.InsuranceStatusCode,
                "nationality_code" => row.NationalityCode,
                "work_permit_status" => row.WorkPermitStatus,
                "service_end_date" => row.ServiceEndDate?.ToString("yyyy-MM-dd"),
                "working_hours_per_month" => row.WorkingHoursPerMonth?.ToString(),
                _ => "set"
            };
            if (string.IsNullOrWhiteSpace(value)) missing.Add(field);
        }
        return missing;
    }
}
