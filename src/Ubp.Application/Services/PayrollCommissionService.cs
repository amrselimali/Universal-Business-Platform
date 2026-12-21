using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// إدارة عمولات التنفيذ وأجر الجلسة من الشاشة (0287): إعدادات المحرك وقواعد
/// الأصناف واستثناءات الموظفين على الأصناف وقوائم المعلّقات وأنواع صرف
/// الموظف. الكتابة بصلاحية تعديل شاشة العمولات، وحسم المعلّقات (استبعاد/
/// إلغاء استبعاد) بصلاحية اعتمادها.
/// </summary>
public sealed partial class PayrollCommissionService
{
    private readonly IPayrollCommissionRepository _repo;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly IEmployeeRepository? _employees;
    private readonly SeniorVisibilityContext _seniorContext;

    public PayrollCommissionService(IPayrollCommissionRepository repo,
        PermissionService permissions, PayrollAuditWriter audit,
        SeniorVisibilityGuard? seniorGuard = null,
        IEmployeeRepository? employees = null,
        SeniorVisibilityContext? seniorContext = null)
    {
        _repo = repo; _permissions = permissions; _audit = audit;
        _seniorGuard = seniorGuard; _employees = employees;
        _seniorContext = seniorContext ?? new SeniorVisibilityContext();
    }

    // حجب الإدارة العليا (0326): قوائم العرض بلا المحجوبين، والحفظ
    // المباشر لهم مرفوض كغير موجود؛ محرك الحساب يقرأ المستودع مباشرة.
    private Task<IReadOnlySet<Guid>> HiddenIdsAsync(CancellationToken ct) =>
        PayrollSeniorVisibility.HiddenIdsAsync(_employees,
            _seniorContext.CanViewSeniorManagement, ct);

    private Task EnsureNotHiddenAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct) => PayrollSeniorVisibility.EnsureNotHiddenAsync(
            _seniorGuard, _employees, actor, employeeId, ct);

    private async Task RequireEditAsync(ActorContext actor, CancellationToken ct)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollCommissions,
                ActionCodes.Edit, ct))
            throw new ForbiddenException();
    }

    /// <summary>
    /// بند عمولة مستهدف بسياسة نسبة/معادلة/إضافي/غياب يعيد حسابه بسياسته
    /// ويبتلع مبلغ المحرك، فيُمنع صراحة عند الحفظ (0300) — الثابت فقط.
    /// </summary>
    private async Task RequireFixedTargetAsync(Guid? payrollItemId,
        CancellationToken ct)
    {
        if (payrollItemId is not { } itemId) return;
        var method = await _repo.PayrollItemPolicyMethodAsync(itemId, ct);
        if (method is not null
            && !string.Equals(method, PayrollItemPolicyMethods.Fixed,
                StringComparison.OrdinalIgnoreCase))
            throw new ValidationAppException(
                "validation.payroll_commission_target_fixed_only");
    }

    public Task<PayrollCommissionSettings> GetSettingsAsync(
        CancellationToken ct = default) => _repo.GetSettingsAsync(ct);

    public async Task SaveSettingsAsync(PayrollCommissionSettings settings,
        ActorContext actor, CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        if (!PayrollCommissionProviderModes.IsValid(settings.ExecutionProviderMode)
            || !PayrollCommissionRevenueBases.IsValid(settings.RevenueBasis)
            || !PayrollSessionFeeGuardModes.IsValid(settings.SessionFeeGuardMode)
            || settings.CollectionTolerance < 0)
            throw new ValidationAppException("validation.payroll_commission_settings");
        if (settings.IsEnabled && settings.PayrollItemId is null)
            throw new ValidationAppException("validation.payroll_commission_item_required");
        await RequireFixedTargetAsync(settings.PayrollItemId, ct);
        await _repo.SaveSettingsAsync(settings, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_commission_settings", "1", "SAVE", null,
            new
            {
                enabled = settings.IsEnabled, item_id = settings.PayrollItemId,
                hold_uncollected = settings.HoldUncollectedEnabled,
                provider_mode = settings.ExecutionProviderMode,
                revenue_basis = settings.RevenueBasis,
                session_guard = settings.SessionFeeGuardMode
            }, ct);
    }

    public Task<IReadOnlyList<PayrollCommissionItemRule>> ListRulesAsync(
        CancellationToken ct = default) => _repo.ListRulesAsync(ct);

    public async Task<Guid> SaveRuleAsync(PayrollCommissionItemRule rule,
        ActorContext actor, CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        if (rule.ItemId == Guid.Empty
            || !PayrollCommissionMethods.IsValid(rule.Method)
            || !PayrollCommissionQuantityBases.IsValid(rule.QuantityBasis)
            || rule.ProfitPercent < 0 || rule.EmployeePercent < 0 || rule.UnitValue < 0
            || rule.MaxPercentOfRevenue < 0)
            throw new ValidationAppException("validation.payroll_commission_rule");
        await RequireFixedTargetAsync(rule.PayrollItemId, ct);
        var id = await _repo.SaveRuleAsync(rule, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_commission_item_rules", id.ToString(),
            "SAVE", null, new
            {
                item_id = rule.ItemId, method = rule.Method,
                profit_percent = rule.ProfitPercent,
                employee_percent = rule.EmployeePercent, unit_value = rule.UnitValue,
                max_percent_of_revenue = rule.MaxPercentOfRevenue,
                payroll_item_id = rule.PayrollItemId,
                excluded = rule.IsExcluded, active = rule.IsActive
            }, ct);
        return id;
    }

    public async Task<IReadOnlyList<PayrollCommissionEmployeeException>> ListExceptionsAsync(
        CancellationToken ct = default)
    {
        var rows = await _repo.ListExceptionsAsync(ct);
        var hidden = await HiddenIdsAsync(ct);
        return hidden.Count == 0 ? rows
            : rows.Where(r => !hidden.Contains(r.EmployeeId)).ToList();
    }

    public async Task<Guid> SaveExceptionAsync(
        PayrollCommissionEmployeeException exception, ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        await EnsureNotHiddenAsync(actor, exception.EmployeeId, ct);
        if (exception.EmployeeId == Guid.Empty || exception.ItemId == Guid.Empty
            || (exception.EmployeePercent is null && exception.UnitValue is null
                && exception.MaxPercentOfRevenue is null)
            || exception.EmployeePercent < 0 || exception.UnitValue < 0
            || exception.MaxPercentOfRevenue < 0)
            throw new ValidationAppException("validation.payroll_commission_exception");
        var id = await _repo.SaveExceptionAsync(exception, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_commission_employee_exceptions",
            id.ToString(), "SAVE", null, new
            {
                employee_id = exception.EmployeeId, item_id = exception.ItemId,
                employee_percent = exception.EmployeePercent,
                unit_value = exception.UnitValue, max_percent_of_revenue = exception.MaxPercentOfRevenue,
                active = exception.IsActive
            }, ct);
        return id;
    }

    public Task<IReadOnlyList<PayrollCommissionEntry>> ListHeldAsync(string status,
        Guid? branchId, CancellationToken ct = default) =>
        _repo.ListEntriesAsync(status, branchId, 500, ct);

    /// <summary>حسم معلّقة من الشاشة: استبعاد صريح أو إلغاؤه (صلاحية اعتماد).</summary>
    public async Task SetEntryExcludedAsync(Guid entryId, bool excluded,
        ActorContext actor, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollCommissions,
                ActionCodes.Approve, ct))
            throw new ForbiddenException();
        await PayrollSeniorVisibility.ResolveAsync(_seniorGuard, _seniorContext, actor, ct);
        if (!await _repo.SetEntryExcludedAsync(entryId, excluded, ct))
            throw new ValidationAppException("validation.not_found");
        await _audit.WriteAsync(actor, "payroll_commission_entries", entryId.ToString(),
            excluded ? "EXCLUDE" : "INCLUDE", null, new { excluded }, ct);
    }

    public Task<IReadOnlyList<PayrollEmployeeExpenseType>> ListExpenseTypesAsync(
        bool activeOnly, CancellationToken ct = default) =>
        _repo.ListExpenseTypesAsync(activeOnly, ct);

    public async Task<Guid> SaveExpenseTypeAsync(PayrollEmployeeExpenseType type,
        ActorContext actor, CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        type.Code = type.Code.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(type.Code)
            || string.IsNullOrWhiteSpace(type.NameAr) || type.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        var id = await _repo.SaveExpenseTypeAsync(type, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_employee_expense_types", id.ToString(),
            "SAVE", null, new
            {
                code = type.Code, account_id = type.AccountId,
                session_fee = type.IsSessionFee, active = type.IsActive
            }, ct);
        return id;
    }
}
