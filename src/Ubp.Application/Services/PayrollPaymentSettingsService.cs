using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// إعدادات سداد الموظف (employee_payment_settings) من ملف الموظف: عرض وإضافة وتعديل وحذف
/// سطر بسطر، بطريقة سداد من طرق فرع الموظف، ومبلغ أو نسبة (أحدهما فقط)، وتاريخ سريان.
/// الصلاحية: «تعديل البيانات الحساسة» على شاشة موظفي المرتبات — لأن رقم الحساب/المحفظة
/// بيانات حساسة. التحقق نفسه المستخدم في نسخ الإعدادات (لا منطق مكرر)، ويُضاف منع
/// سطرين لنفس الطريقة في نفس الفترة.
/// </summary>
public sealed class PayrollPaymentSettingsService
{
    private readonly IPayrollFoundationRepository _foundation;
    private readonly ITreasuryRepository _treasury;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;
    private readonly PayrollConfigurationValidationService _validation;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly IEmployeeRepository? _employees;
    private readonly SeniorVisibilityContext? _seniorContext;

    public PayrollPaymentSettingsService(IPayrollFoundationRepository foundation,
        ITreasuryRepository treasury, PermissionService permissions, PayrollAuditWriter audit,
        PayrollConfigurationValidationService validation,
        SeniorVisibilityGuard? seniorGuard = null, IEmployeeRepository? employees = null,
        SeniorVisibilityContext? seniorContext = null)
    {
        _foundation = foundation; _treasury = treasury; _permissions = permissions;
        _audit = audit; _validation = validation;
        _seniorGuard = seniorGuard; _employees = employees; _seniorContext = seniorContext;
    }

    private async Task RequireAsync(ActorContext actor, CancellationToken ct) =>
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollEmployees,
            ActionCodes.SensitiveEdit, ct: ct);

    public async Task<IReadOnlyList<PayrollPaymentSetting>> ListAsync(ActorContext actor,
        Guid employeeId, CancellationToken ct = default)
    {
        await RequireAsync(actor, ct);
        await PayrollSeniorVisibility.ResolveAsync(_seniorGuard, _seniorContext, actor, ct);
        await PayrollSeniorVisibility.EnsureNotHiddenAsync(
            _seniorGuard, _employees, actor, employeeId, ct);
        return await _foundation.ListAllPaymentSettingsAsync(employeeId, ct);
    }

    /// <summary>طرق السداد المتاحة لفرع الموظف (treasury_methods النشطة على خزائن الفرع).</summary>
    public async Task<IReadOnlyList<TreasuryMethod>> ListMethodsAsync(ActorContext actor,
        Guid branchId, CancellationToken ct = default)
    {
        await RequireAsync(actor, ct);
        return await _treasury.ListBranchMethodsAsync(branchId, ct);
    }

    public async Task<Guid> SaveAsync(ActorContext actor, PayrollPaymentSetting setting,
        CancellationToken ct = default)
    {
        await RequireAsync(actor, ct);
        await PayrollSeniorVisibility.EnsureNotHiddenAsync(
            _seniorGuard, _employees, actor, setting.EmployeeId, ct);
        if (setting.EmployeeId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        // (0314) الطريقة تُحدَّد بمعرّفها: الكود وحده 'DEFAULT' يتكرر بين الخزائن، فحفظ
        // الكود وحده يجعل الاختيار غامضاً (يُعرض «فورى» ويُصرف من أول خزينة).
        if (setting.TreasuryMethodId is not { } methodId || methodId == Guid.Empty)
            throw new ValidationAppException("validation.payroll_payment_method_required");
        var method = await _treasury.GetMethodAsync(methodId, ct)
            ?? throw new ValidationAppException("validation.payroll_payment_method_invalid",
                new Dictionary<string, string> { ["method"] = methodId.ToString() });
        // الكود يُشتق من الطريقة المختارة (ويُخزَّن معها للتوافق والتقارير).
        setting.PaymentMethodCode = method.Code;
        if (setting.Amount is null == setting.Percentage is null)
            throw new ValidationAppException("validation.payroll_payment_setting_value");
        if (setting.EffectiveTo is { } to && to < setting.EffectiveFrom)
            throw new ValidationAppException("validation.payroll_payment_setting_dates");

        var existing = (await _foundation.ListAllPaymentSettingsAsync(setting.EmployeeId, ct))
            .Where(x => x.Id != setting.Id).ToList();

        // منع سطرين لنفس الطريقة في فترة متداخلة (لا يُترك للواجهة).
        var overlaps = existing.Any(x =>
            (x.TreasuryMethodId is { } existingMethod
                ? existingMethod == setting.TreasuryMethodId
                : string.Equals(x.PaymentMethodCode, setting.PaymentMethodCode.Trim(),
                    StringComparison.OrdinalIgnoreCase)) &&
            x.EffectiveFrom <= (setting.EffectiveTo ?? DateOnly.MaxValue) &&
            setting.EffectiveFrom <= (x.EffectiveTo ?? DateOnly.MaxValue));
        if (overlaps)
            throw new ValidationAppException("validation.payroll_payment_setting_overlap");

        var proposed = existing.Append(setting).ToList();
        var errors = _validation.ValidatePaymentSettings(proposed);
        if (errors.Count > 0)
            throw new ValidationAppException("validation.payroll_payment_setting_invalid",
                new Dictionary<string, string> { ["detail"] = errors[0] });

        var id = await _foundation.SavePaymentSettingAsync(setting, ct);
        await _audit.WriteAsync(actor, "employee_payment_settings", id.ToString(),
            setting.Id == Guid.Empty ? "INSERT" : "UPDATE", null, new
            {
                setting.EmployeeId, setting.PaymentMethodCode, setting.TreasuryMethodId,
                setting.Amount,
                setting.Percentage, setting.AccountReference, setting.EffectiveFrom,
                setting.EffectiveTo
            }, ct);
        return id;
    }

    /// <summary>تصنيفات صرف المرتبات (0377): يسميها صاحب المشروع بنفسه ويربط
    /// الموظفين بها لفلترة خطة الصرف الموحدة — كل موظف بطريقته المسجلة.</summary>
    public async Task<IReadOnlyList<PayrollPaymentCategory>> ListCategoriesAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        await RequireAsync(actor, ct);
        return await _foundation.ListPaymentCategoriesAsync(ct);
    }

    public async Task<Guid> SaveCategoryAsync(ActorContext actor, string name,
        CancellationToken ct = default)
    {
        await RequireAsync(actor, ct);
        if (string.IsNullOrWhiteSpace(name))
            throw new ValidationAppException("validation.required_fields");
        var id = await _foundation.SavePaymentCategoryAsync(
            new PayrollPaymentCategory { Name = name.Trim() }, ct);
        await _audit.WriteAsync(actor, "payroll_payment_categories", id.ToString(),
            "INSERT", null, new { Name = name.Trim() }, ct);
        return id;
    }

    public async Task<Guid?> GetEmployeeCategoryAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct = default)
    {
        await RequireAsync(actor, ct);
        return await _foundation.GetEmployeePaymentCategoryAsync(employeeId, ct);
    }

    public async Task SetEmployeeCategoryAsync(ActorContext actor, Guid employeeId,
        Guid? categoryId, CancellationToken ct = default)
    {
        await RequireAsync(actor, ct);
        await PayrollSeniorVisibility.EnsureNotHiddenAsync(
            _seniorGuard, _employees, actor, employeeId, ct);
        await _foundation.SetEmployeePaymentCategoryAsync(employeeId, categoryId, ct);
        await _audit.WriteAsync(actor, "employees", employeeId.ToString(),
            "PAYMENT_CATEGORY", null, new { categoryId }, ct);
    }

    public async Task DeleteAsync(ActorContext actor, Guid id, CancellationToken ct = default)
    {
        await RequireAsync(actor, ct);
        var employeeId = await _foundation.DeletePaymentSettingAsync(id, ct);
        if (employeeId is null) throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "employee_payment_settings", id.ToString(), "DELETE",
            new { EmployeeId = employeeId }, null, ct);
    }
}
