using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// جزء قواعد العمولة على التصنيف واستثناءات الموظفين عليها (0290) من خدمة
/// شاشة العمولات: قراءة وحفظ بصلاحية تعديل الشاشة وتدقيق، ومعاينة أثر قبل
/// الحفظ حتى لا تُفرَّج عمولات قديمة بلا علم.
/// </summary>
public sealed partial class PayrollCommissionService
{
    public Task<IReadOnlyList<PayrollCommissionCategoryRule>> ListCategoryRulesAsync(
        CancellationToken ct = default) => _repo.ListCategoryRulesAsync(ct);

    public async Task<Guid> SaveCategoryRuleAsync(PayrollCommissionCategoryRule rule,
        ActorContext actor, CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        if (rule.CategoryId == Guid.Empty
            || !PayrollCommissionMethods.IsValid(rule.Method)
            || !PayrollCommissionQuantityBases.IsValid(rule.QuantityBasis)
            || rule.ProfitPercent < 0 || rule.EmployeePercent < 0 || rule.UnitValue < 0
            || rule.MaxPercentOfRevenue < 0)
            throw new ValidationAppException("validation.payroll_commission_category_rule");
        await RequireFixedTargetAsync(rule.PayrollItemId, ct);
        if (rule.EffectiveFrom == default)
            throw new ValidationAppException(
                "validation.payroll_commission_effective_from_required");
        var id = await _repo.SaveCategoryRuleAsync(rule, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_commission_category_rules", id.ToString(),
            "SAVE", null, new
            {
                category_id = rule.CategoryId, method = rule.Method,
                profit_percent = rule.ProfitPercent,
                employee_percent = rule.EmployeePercent, unit_value = rule.UnitValue,
                max_percent_of_revenue = rule.MaxPercentOfRevenue,
                payroll_item_id = rule.PayrollItemId,
                excluded = rule.IsExcluded, active = rule.IsActive,
                effective_from = rule.EffectiveFrom
            }, ct);
        return id;
    }

    public async Task<IReadOnlyList<PayrollCommissionEmployeeCategoryException>>
        ListCategoryExceptionsAsync(CancellationToken ct = default)
    {
        var rows = await _repo.ListCategoryExceptionsAsync(ct);
        var hidden = await HiddenIdsAsync(ct);
        return hidden.Count == 0 ? rows
            : rows.Where(r => !hidden.Contains(r.EmployeeId)).ToList();
    }

    public async Task<Guid> SaveCategoryExceptionAsync(
        PayrollCommissionEmployeeCategoryException exception, ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        await EnsureNotHiddenAsync(actor, exception.EmployeeId, ct);
        if (exception.EmployeeId == Guid.Empty || exception.CategoryId == Guid.Empty
            || (exception.EmployeePercent is null && exception.UnitValue is null
                && exception.MaxPercentOfRevenue is null)
            || exception.EmployeePercent < 0 || exception.UnitValue < 0
            || exception.MaxPercentOfRevenue < 0)
            throw new ValidationAppException(
                "validation.payroll_commission_category_exception");
        var id = await _repo.SaveCategoryExceptionAsync(exception, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_commission_employee_category_exceptions",
            id.ToString(), "SAVE", null, new
            {
                employee_id = exception.EmployeeId, category_id = exception.CategoryId,
                employee_percent = exception.EmployeePercent,
                unit_value = exception.UnitValue, max_percent_of_revenue = exception.MaxPercentOfRevenue,
                active = exception.IsActive
            }, ct);
        return id;
    }

    /// <summary>
    /// أثر قاعدة تصنيف قبل حفظها: سطور التنفيذ التي سيغطيها نطاقها من تاريخ
    /// السريان، وعدد الموظفين، والإيراد، وكم منها معلّق اليوم. بلا أي كتابة.
    /// </summary>
    public async Task<PayrollCommissionCategoryImpact> PreviewCategoryRuleAsync(
        Guid categoryId, DateOnly effectiveFrom, CancellationToken ct = default)
    {
        if (categoryId == Guid.Empty)
            throw new ValidationAppException("validation.payroll_commission_category_rule");
        if (effectiveFrom == default)
            throw new ValidationAppException(
                "validation.payroll_commission_effective_from_required");
        var settings = await _repo.GetSettingsAsync(ct);
        return await _repo.PreviewCategoryRuleAsync(categoryId, effectiveFrom,
            settings.RevenueBasis, ct);
    }
}
