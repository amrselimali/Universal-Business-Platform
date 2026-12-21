using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;
using Ubp.Core.Contracts;
using Ubp.Core.Security;

namespace Ubp.Infrastructure.Repositories;


public sealed partial class PayrollConfigurationRepository : IPayrollConfigurationRepository
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;

    public PayrollConfigurationRepository(IDbConnectionFactory factory,
        SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    public async Task<IReadOnlyList<PayrollItem>> ListItemsAsync(bool includeInactive = false,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollItem>(new CommandDefinition("""
            SELECT pi.id AS Id, pi.code AS Code, pi.name_ar AS NameAr, pi.name_en AS NameEn,
                pi.category_code AS CategoryCode, pi.nature AS Nature, pi.account_id AS AccountId,
                acc.name_ar AS AccountName, pi.is_variable AS IsVariable,
                pi.affects_net_salary AS AffectsNetSalary, pi.is_taxable AS IsTaxable,
                pi.is_insurable AS IsInsurable, pi.employer_borne AS EmployerBorne,
                pi.allow_negative AS AllowNegative, pi.manual_sort_code AS ManualSortCode,
                pi.commission_ignore_profit_percent AS CommissionIgnoreProfitPercent,
                pi.version AS Version
            FROM payroll_items pi
            LEFT JOIN accounts acc ON acc.id = pi.account_id
            WHERE (@includeInactive OR pi.is_active)
            ORDER BY pi.code
            """, new { includeInactive }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollFormula>> ListFormulasAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollFormula>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, expression AS Expression, version AS Version
            FROM payroll_formulas WHERE is_active ORDER BY code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollPolicy>> ListPoliciesAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollPolicy>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, scope_type AS ScopeType, scope_id AS ScopeId,
                priority AS Priority, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                effect_type AS EffectType, value_expression AS ValueExpression,
                is_approved AS IsApproved, version AS Version
            FROM payroll_policies ORDER BY code, effective_from DESC
            """, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// سياسة الحضور الفعالة للموظف من ورديته السارية في التاريخ (0276) — الوردية تحمل
    /// الآن خصم الغياب وأساسه ومعامل الإضافي والتنسيب وأيام العطلة، وساعات يوم العمل
    /// تُشتق من دقائقها المجدولة. بلا إسناد: القيم الافتراضية (8 ساعات/يوم).
    /// </summary>
    public async Task<PayrollAttendanceSettings> GetEmployeeAttendancePolicyAsync(
        Guid employeeId, DateOnly asOf, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var shift = await connection.QuerySingleOrDefaultAsync<AttendanceShift>(new CommandDefinition("""
            SELECT s.id AS Id, s.code AS Code, s.name_ar AS NameAr,
                to_char(s.start_time, 'HH24:MI') AS StartTime,
                to_char(s.end_time, 'HH24:MI') AS EndTime, s.crosses_midnight AS CrossesMidnight,
                s.break_minutes AS BreakMinutes, s.grace_minutes AS GraceMinutes,
                s.overtime_after_minutes AS OvertimeAfterMinutes,
                s.late_basis AS LateBasis, s.overtime_basis AS OvertimeBasis,
                s.weekend_as_overtime AS WeekendAsOvertime,
                s.weekend_multiplier_mode AS WeekendMultiplierMode,
                s.overtime_enabled AS OvertimeEnabled,
                s.lateness_deduction_enabled AS LatenessDeductionEnabled,
                s.absence_enabled AS AbsenceDeductionEnabled, s.absence_basis AS AbsenceBasis,
                s.overtime_multiplier AS OvertimeMultiplier,
                s.proration_method AS ProrationMethod, s.weekend_days AS WeekendDays,
                s.day_deduction_basis AS DayDeductionBasis,
                s.day_deduction_divisor AS DayDeductionDivisor,
                s.incomplete_punch_enabled AS IncompletePunchEnabled,
                to_char(s.incomplete_threshold_time, 'HH24:MI') AS IncompleteThresholdTime,
                s.apply_rules_in_cycle AS ApplyRulesInCycle,
                s.lateness_by_arrival_enabled AS LatenessByArrivalEnabled,
                s.overtime_tier2_threshold_hours AS OvertimeTier2ThresholdHours,
                s.overtime_tier2_multiplier AS OvertimeTier2Multiplier,
                s.rest_day_allowance AS RestDayAllowance,
                s.no_attendance_alert_mode AS NoAttendanceAlertMode,
                s.paid_leave_clears_absence AS PaidLeaveClearsAbsence,
                s.is_active AS IsActive
            FROM attendance_shift_assignments a
            JOIN attendance_shifts s ON s.id = a.shift_id
            WHERE a.employee_id = @employeeId AND a.is_active AND s.is_active
              AND a.effective_from <= @asOf
              AND (a.effective_to IS NULL OR a.effective_to >= @asOf)
            ORDER BY a.effective_from DESC
            LIMIT 1
            """, new { employeeId, asOf }, cancellationToken: ct));
        return PayrollShiftPolicies.ResolveSettings(shift);
    }

    /// <summary>مفتاح «خصم التأخيرات» من وردية الموظف السارية (0295) — بلا وردية يبقى مفعّلاً.</summary>
    public async Task<bool> GetEmployeeLatenessDeductionEnabledAsync(Guid employeeId, DateOnly asOf,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT COALESCE(s.lateness_deduction_enabled, true)
            FROM attendance_shift_assignments a
            JOIN attendance_shifts s ON s.id = a.shift_id
            WHERE a.employee_id = @employeeId AND a.is_active AND s.is_active
              AND a.effective_from <= @asOf
              AND (a.effective_to IS NULL OR a.effective_to >= @asOf)
            ORDER BY a.effective_from DESC
            LIMIT 1
            """, new { employeeId, asOf }, cancellationToken: ct));
    }

    /// <summary>توحيد أيام العطلة إلى الصيغة القانونية ("Friday,Saturday")، أو null إن لم تُضبط.</summary>
    private static string? NormalizeWeekendDays(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : PayrollWeekendDays.Format(PayrollWeekendDays.Parse(value));

    public async Task<IReadOnlyList<PayrollItemVersion>> ListItemVersionsAsync(Guid itemId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollItemVersion>(new CommandDefinition("""
            SELECT id AS Id, payroll_item_id AS PayrollItemId, effective_from AS EffectiveFrom,
                effective_to AS EffectiveTo, calculation_type AS CalculationType,
                formula_code AS FormulaCode, minimum_value AS MinimumValue,
                maximum_value AS MaximumValue, rounding_mode AS RoundingMode,
                version AS Version, is_approved AS IsApproved
            FROM payroll_item_versions WHERE payroll_item_id = @itemId
            ORDER BY effective_from DESC
            """, new { itemId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollDataSource>> ListDataSourcesAsync(bool includeInactive = false,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollDataSource>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, provider_code AS ProviderCode,
                aggregation_code AS AggregationCode, include_cancelled AS IncludeCancelled,
                is_active AS IsActive, version AS Version
            FROM payroll_data_sources WHERE (@includeInactive OR is_active) ORDER BY code
            """, new { includeInactive }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateItemAsync(PayrollItem item, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(item.Code) || string.IsNullOrWhiteSpace(item.NameAr))
            throw new ArgumentException("Payroll item code and Arabic name are required.", nameof(item));
        if (!PayrollItemNatures.IsValid(item.Nature))
            item.Nature = PayrollItemNatures.Addition;
        // بند خصم بلا حساب مرفوض من المستودع نفسه — لا من الشاشة/القالب فقط
        // (الفجوة 1أ ممتدة إلى الإنشاء: مسار مباشر كان ينشئ بند خصم بـ NULL).
        if (string.Equals(item.Nature, PayrollItemNatures.Deduction, StringComparison.OrdinalIgnoreCase)
            && (item.AccountId is null || item.AccountId == Guid.Empty))
            throw new ValidationAppException("validation.payroll_item_account_required",
                new Dictionary<string, string> { ["item"] = item.Code });
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_items
                (id, code, name_ar, name_en, category_code, nature, account_id, is_variable,
                 affects_net_salary, is_taxable, is_insurable, employer_borne, allow_negative,
                 manual_sort_code)
            VALUES (@Id, @Code, @NameAr, @NameEn, @CategoryCode, @Nature, @AccountId, @IsVariable,
                @AffectsNetSalary, @IsTaxable, @IsInsurable, @EmployerBorne, @AllowNegative,
                @ManualSortCode)
            RETURNING id
            """, item, cancellationToken: ct));
    }

    /// <summary>بنود الخصم التي لا يجوز أن تبقى بلا حساب مربوط (الفجوة 1أ):
    /// مسح حساب أحدها مرفوض من المستودع نفسه — لا من الشاشة فقط.</summary>
    private static readonly HashSet<string> DeductionAccountRequiredCodes = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "LOAN_DEDUCTION", "PENALTY_DEDUCTION", "ABSENCE_DEDUCTION", "OVERTIME",
        "EMPLOYEE_SESSION_DEDUCTION"
    };

    public async Task UpdateItemAccountingAsync(Guid itemId, string nature, Guid? accountId,
        int? manualSortCode, CancellationToken ct = default)
    {
        if (!PayrollItemNatures.IsValid(nature))
            throw new ValidationAppException("validation.payroll_item_required");
        await using var connection = await _factory.OpenAsync(ct);
        if (accountId is null || accountId == Guid.Empty)
        {
            // الفجوة 1أ — حارس منع مسح حساب بند الخصم: الحساب الفارغ مرفوض
            // لبنود الخصم الأربعة (الفشل الصريح وقت الحساب 1ب والتوحيد 1ج لا
            // يغنيان عن المنع من المصدر)؛ وبند غير الخصم يُمسح كما قبل.
            // ويمتد الحارس إلى أي بند خصم آخر (طبيعته الحالية أو الجديدة
            // خصم)، لا الأكواد الأربعة فقط. بند غير موجود يُترك لتحديث
            // الصفر أدناه ليرمي not_found كقبل.
            var row = await connection.QuerySingleOrDefaultAsync<(string? Code, string? Nature)>(
                new CommandDefinition("""
                    SELECT code AS Code, nature AS Nature FROM payroll_items WHERE id = @itemId
                    """, new { itemId }, cancellationToken: ct));
            if (row.Code is not null
                && (DeductionAccountRequiredCodes.Contains(row.Code)
                    || string.Equals(row.Nature, PayrollItemNatures.Deduction,
                        StringComparison.OrdinalIgnoreCase)
                    || string.Equals(nature, PayrollItemNatures.Deduction,
                        StringComparison.OrdinalIgnoreCase)))
                throw new ValidationAppException("validation.payroll_item_account_required",
                    new Dictionary<string, string> { ["item"] = row.Code });
        }
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_items SET nature = @nature, account_id = @accountId,
                manual_sort_code = @manualSortCode
            WHERE id = @itemId
            """, new { itemId, nature, accountId, manualSortCode }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    /// <summary>
    /// حفظ الكود اليدوي وحده (0293): UPDATE على عمود واحد فقط، فيبقى ربط
    /// الحساب والطبيعة كما هما مهما كانت حالة الواجهة.
    /// </summary>
    /// <summary>
    /// علم «تجاهل نسبة ربح الصنف» على بند المرتبات (0302): UPDATE على عمود
    /// واحد فقط، فلا يمسّ ربط الحساب ولا الطبيعة ولا أي حساب قائم.
    /// </summary>
    public async Task UpdateItemCommissionIgnoreProfitAsync(Guid itemId, bool ignore,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_items SET commission_ignore_profit_percent = @ignore
            WHERE id = @itemId
            """, new { itemId, ignore }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task UpdateItemManualSortCodeAsync(Guid itemId, int? manualSortCode,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_items SET manual_sort_code = @manualSortCode
            WHERE id = @itemId
            """, new { itemId, manualSortCode }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    /// <summary>
    /// تصحيح تصنيف البند وحده: UPDATE على عمود واحد، وبقيمة معروفة فقط
    /// (استحقاق/خصم) فلا يُكتب تصنيف غير معروف جديد من أي مسار — وهو
    /// مكان إصلاح ما تنبّه عليه ملاحظات الدورة من شاشة بنود المرتبات.
    /// </summary>
    public async Task UpdateItemCategoryAsync(Guid itemId, string categoryCode,
        CancellationToken ct = default)
    {
        if (!PayrollItemCategories.IsKnown(categoryCode))
            throw new ValidationAppException(
                "validation.payroll_item_category_unknown");
        var normalized = string.Equals(categoryCode,
                PayrollItemCategories.Earning, StringComparison.OrdinalIgnoreCase)
            ? PayrollItemCategories.Earning
            : PayrollItemCategories.Deduction;
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_items SET category_code = @normalized
            WHERE id = @itemId
            """, new { itemId, normalized }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }
}
