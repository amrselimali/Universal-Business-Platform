using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// إعداد نطاق التراكم الضريبي لكل سنة (COMPANY/BRANCH) بصلاحية مستقلة — فترات
/// (0268): فترة = من شهر إلى شهر (أو مفتوحة)، بنطاقها وسياسة نقل رصيدها.
/// قاعدة القفل: فترة جديدة (effective_from جديد) بنطاق مختلف مسموحة حتى بعد
/// وجود حركات ضريبية في السنة — تراكمها يبدأ من صفر تحت النطاق الجديد؛ أما
/// تعديل فترة قائمة (نفس effective_from) إلى نطاق مختلف فيبقى مسدوداً عندما
/// تكون للفترة حركات ضريبية منشورة في نطاقها.
/// </summary>
public sealed class PayrollTaxSettingsService
{
    private readonly IPayrollStatutoryRepository _statutory;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;

    public PayrollTaxSettingsService(IPayrollStatutoryRepository statutory, PermissionService permissions,
        PayrollAuditWriter audit)
    {
        _statutory = statutory;
        _permissions = permissions;
        _audit = audit;
    }

    public Task<PayrollTaxSettings?> GetAsync(Guid companyId, string taxYearCode, DateOnly asOf,
        CancellationToken ct = default) => _statutory.GetTaxSettingsAsync(companyId, taxYearCode, asOf, ct);

    /// <summary>كل فترات النطاق المحفوظة للشركة والسنة مرتبة من الأقدم.</summary>
    public Task<IReadOnlyList<PayrollTaxSettings>> ListAsync(Guid companyId, string taxYearCode,
        CancellationToken ct = default) => _statutory.ListTaxSettingsAsync(companyId, taxYearCode, ct);

    public async Task<Guid> SaveAsync(PayrollTaxSettings settings, ActorContext actor,
        CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollTaxConfiguration, ActionCodes.Edit, ct))
            throw new ForbiddenException();
        if (!PayrollTaxScopes.IsValid(settings.ScopeType))
            throw new ValidationAppException("validation.payroll_employee_status_invalid");
        if (settings.EffectiveTo is { } to && to < settings.EffectiveFrom)
            throw new ValidationAppException("validation.tax_period_invalid_range");

        var periods = await _statutory.ListTaxSettingsAsync(settings.CompanyId, settings.TaxYearCode, ct);
        var yearEnd = new DateOnly(int.TryParse(settings.TaxYearCode, out var y) ? y : settings.EffectiveFrom.Year,
            12, 31);
        var newTo = settings.EffectiveTo ?? yearEnd;
        // لا تداخل مع فترة أخرى (غير الفترة الجاري تعديلها بنفس effective_from).
        foreach (var other in periods)
        {
            if (other.EffectiveFrom == settings.EffectiveFrom) continue;
            var otherTo = other.EffectiveTo ?? yearEnd;
            if (settings.EffectiveFrom <= otherTo && newTo >= other.EffectiveFrom)
                throw new ValidationAppException("validation.tax_period_overlap");
        }

        var sameFrom = periods.FirstOrDefault(p => p.EffectiveFrom == settings.EffectiveFrom);
        if (sameFrom is not null &&
            !string.Equals(sameFrom.ScopeType, settings.ScopeType, StringComparison.OrdinalIgnoreCase))
        {
            // تعديل فترة قائمة إلى نطاق مختلف: مسدود فقط عندما تكون للفترة
            // حركات ضريبية منشورة في نطاقها المخزّن.
            var inRange = await _statutory.CountTaxTransactionsInRangeAsync(settings.CompanyId,
                settings.TaxYearCode, sameFrom.EffectiveFrom, sameFrom.EffectiveTo ?? yearEnd, ct);
            if (inRange > 0)
                throw new ValidationAppException("validation.tax_scope_locked");
        }
        // فترة جديدة (effective_from جديد) بنطاق مختلف: مسموحة حتى مع حركات
        // في السنة — تراكمها يبدأ من صفر تحت النطاق الجديد، ورصيد الفترة
        // القديمة يبقى كما هو للتاريخ.

        var existing = sameFrom;
        var id = await _statutory.SaveTaxSettingsAsync(settings, ct);
        await _audit.WriteAsync(actor, "payroll_tax_settings", id.ToString(), "UPDATE",
            existing is null ? null : new { scope = existing.ScopeType },
            new { scope = settings.ScopeType, carry = settings.BranchCarryPolicy }, ct);
        return id;
    }
}
