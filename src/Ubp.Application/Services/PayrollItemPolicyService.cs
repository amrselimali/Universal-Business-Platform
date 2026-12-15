using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// حفظ سياسات حساب بنود المرتبات (0270): تحقق من الطريقة والبارامترات، ورفض
/// التداخل مع فترة أخرى (نفس نمط فترات النطاق الضريبي: نفس effective_from =
/// تحديث موضعي، وجديد = فترة جديدة). سياسة غير مفعّلة تُعامل كغياب سياسة.
/// </summary>
public sealed class PayrollItemPolicyService
{
    private readonly IPayrollConfigurationRepository _configuration;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;

    public PayrollItemPolicyService(IPayrollConfigurationRepository configuration,
        PermissionService permissions, PayrollAuditWriter audit)
    {
        _configuration = configuration;
        _permissions = permissions;
        _audit = audit;
    }

    public Task<IReadOnlyList<PayrollItemPolicy>> ListAsync(Guid? itemId = null,
        CancellationToken ct = default) => _configuration.ListItemPoliciesAsync(itemId, ct);

    public async Task<Guid> SaveAsync(PayrollItemPolicy policy, ActorContext actor,
        CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollItemPolicies, ActionCodes.Edit, ct))
            throw new ForbiddenException();
        if (!PayrollItemPolicyMethods.IsValid(policy.Method))
            throw new ValidationAppException("validation.payroll_policy_method");
        if (policy.EffectiveTo is not null && policy.EffectiveTo < policy.EffectiveFrom)
            throw new ValidationAppException("validation.tax_period_invalid_range");

        var items = await _configuration.ListItemsAsync(true, ct);
        var item = items.FirstOrDefault(x => x.Id == policy.PayrollItemId)
            ?? throw new ValidationAppException("validation.not_found");
        var isSystem = PayrollSystemItemCodes.IsSystemItem(item.Code);
        var @params = PayrollItemPolicyParams.Parse(policy.Parameters);

        // مفاتيح قاعدة الغياب لليوم بلا صف (0271) تخص طريقة absence فقط — غيرها تُصفَّر.
        if (!string.Equals(policy.Method, PayrollItemPolicyMethods.Absence,
                StringComparison.OrdinalIgnoreCase))
        {
            policy.MissingDayAsAbsence = false;
            policy.OnlyTimeManaged = false;
            policy.ExcludeWeekends = false;
            policy.ExcludeApprovedLeaves = false;
        }

        switch (policy.Method)
        {
            case PayrollItemPolicyMethods.Fixed:
                if (isSystem)
                    throw new ValidationAppException("validation.payroll_policy_system_item",
                        new Dictionary<string, string> { ["item"] = item.Code });
                policy.FormulaCode = null;
                policy.Parameters = "{}";
                break;
            case PayrollItemPolicyMethods.Percentage:
                if (isSystem)
                    throw new ValidationAppException("validation.payroll_policy_system_item",
                        new Dictionary<string, string> { ["item"] = item.Code });
                if (@params.Percent is not { } percent || percent <= 0 || percent > 1000)
                    throw new ValidationAppException("validation.payroll_policy_percent");
                if (!PayrollItemPolicyBases.IsValid(@params.Base))
                    throw new ValidationAppException("validation.payroll_policy_base");
                policy.FormulaCode = null;
                policy.Parameters = PayrollItemPolicyParams.ToJson(percent, @params.Base);
                break;
            case PayrollItemPolicyMethods.Formula:
                if (isSystem)
                    throw new ValidationAppException("validation.payroll_policy_system_item",
                        new Dictionary<string, string> { ["item"] = item.Code });
                if (string.IsNullOrWhiteSpace(policy.FormulaCode))
                    throw new ValidationAppException("validation.payroll_policy_formula");
                var formulas = await _configuration.ListFormulasAsync(ct);
                if (formulas.All(f => !string.Equals(f.Code, policy.FormulaCode,
                        StringComparison.OrdinalIgnoreCase)))
                    throw new ValidationAppException("validation.payroll_policy_formula");
                policy.Parameters = "{}";
                break;
            case PayrollItemPolicyMethods.Overtime:
                if (!string.Equals(item.Code, PayrollSystemItemCodes.Overtime,
                        StringComparison.OrdinalIgnoreCase))
                    throw new ValidationAppException("validation.payroll_policy_method");
                ValidateAttendanceParams(@params);
                policy.FormulaCode = null;
                policy.Parameters = PayrollItemPolicyParams.ToJson(
                    new PayrollAttendanceSettings
                    {
                        OvertimeMultiplier = @params.OvertimeMultiplier ?? 1m,
                        HoursPerDay = @params.HoursPerDay ?? 0m,
                        ProrationMethod = @params.ProrationMethod ?? PayrollProrationMethods.Calendar,
                        WeekendDays = @params.WeekendDays
                    }, includeAbsence: false);
                break;
            case PayrollItemPolicyMethods.Absence:
                // (0295) نفس الطريقة تخدم بند الغياب وبند التأخير؛ ومفتاح absence_enabled
                // في سياسة بند التأخير يعني «تفعيل خصم التأخير».
                if (!string.Equals(item.Code, PayrollSystemItemCodes.AbsenceDeduction,
                        StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(item.Code, PayrollSystemItemCodes.LateDeduction,
                        StringComparison.OrdinalIgnoreCase))
                    throw new ValidationAppException("validation.payroll_policy_method");
                ValidateAttendanceParams(@params);
                if (@params.AbsenceBasis is not null &&
                    !PayrollAttendanceBases.IsValid(@params.AbsenceBasis))
                    throw new ValidationAppException("validation.payroll_policy_method");
                policy.FormulaCode = null;
                policy.Parameters = PayrollItemPolicyParams.ToJson(
                    new PayrollAttendanceSettings
                    {
                        AbsenceDeductionEnabled = @params.AbsenceEnabled ?? true,
                        AbsenceBasis = @params.AbsenceBasis ?? PayrollAttendanceBases.Gross,
                        HoursPerDay = @params.HoursPerDay ?? 0m,
                        ProrationMethod = @params.ProrationMethod ?? PayrollProrationMethods.Calendar,
                        WeekendDays = @params.WeekendDays
                    }, includeAbsence: true);
                break;
        }

        // تداخل النوافذ: نفس effective_from يُستثنى (تحديث موضعي)؛ وسياسة جديدة
        // تبدأ قبل فترة قائمة وتغطي بدايتها مرفوضة. أما سياسة تبدأ بعد بداية فترة
        // قائمة فتغلقها تلقائياً في المستودع (تنتهي اليوم السابق — إحلال للأمام)،
        // فتُطبَّق الجديدة من تاريخها؛ وبلا ذلك يستحيل إنشاء فترة ثانية أبداً لأن
        // السياسة المزروعة مفتوحة النهاية من 2000-01-01.
        var existing = await _configuration.ListItemPoliciesAsync(policy.PayrollItemId, ct);
        // تحديث موضعي (نفس effective_from): النهاية غير المذكورة تُورث من الفترة
        // القائمة بدل أن تُفتح — وإلا يغطي التحديث بداية فترة لاحقة ويُرفض تداخلاً.
        var sameFrom = existing.FirstOrDefault(o => o.EffectiveFrom == policy.EffectiveFrom);
        if (sameFrom is not null && policy.EffectiveTo is null)
            policy.EffectiveTo = sameFrom.EffectiveTo;
        var newTo = policy.EffectiveTo ?? DateOnly.MaxValue;
        foreach (var other in existing)
        {
            if (other.EffectiveFrom == policy.EffectiveFrom) continue;
            if (policy.EffectiveFrom < other.EffectiveFrom && newTo >= other.EffectiveFrom)
                throw new ValidationAppException("validation.payroll_policy_overlap");
        }

        var id = await _configuration.SaveItemPolicyAsync(policy, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_item_policies", id.ToString(), "SAVE", null,
            new
            {
                item = item.Code, method = policy.Method,
                effective_from = policy.EffectiveFrom, effective_to = policy.EffectiveTo
            }, ct);
        return id;
    }

    public async Task SetActiveAsync(Guid policyId, bool isActive, ActorContext actor,
        CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollItemPolicies, ActionCodes.Edit, ct))
            throw new ForbiddenException();
        await _configuration.SetItemPolicyActiveAsync(policyId, isActive, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_item_policies", policyId.ToString(),
            isActive ? "ACTIVATE" : "DEACTIVATE", null, new { is_active = isActive }, ct);
    }

    private static void ValidateAttendanceParams(PayrollItemPolicyParams @params)
    {
        if (@params.OvertimeMultiplier is { } multiplier && (multiplier < 0 || multiplier > 10))
            throw new ValidationAppException("validation.payroll_attendance_overtime_multiplier");
        if (@params.HoursPerDay is { } hours && (hours <= 0 || hours > 24))
            throw new ValidationAppException("validation.payroll_attendance_hours_per_day");
        if (@params.ProrationMethod is not null &&
            !PayrollProrationMethods.IsValid(@params.ProrationMethod))
            throw new ValidationAppException("validation.payroll_attendance_proration_method");
        if (@params.WeekendDays is not null && !PayrollWeekendDays.IsValid(@params.WeekendDays))
            throw new ValidationAppException("validation.payroll_attendance_weekend_days");
    }
}
