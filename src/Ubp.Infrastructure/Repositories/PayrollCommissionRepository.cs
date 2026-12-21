using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// مستودع عمولات التنفيذ وأجر الجلسة (0287): إعدادات المحرك وقواعد الأصناف
/// واستثناءات الموظفين ودفتر العمولة وأنواع صرف الموظف ومصروفاته.
/// </summary>
public interface IPayrollCommissionRepository
{
    Task<PayrollCommissionSettings> GetSettingsAsync(CancellationToken ct = default);
    Task SaveSettingsAsync(PayrollCommissionSettings settings, Guid? userId,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCommissionItemRule>> ListRulesAsync(
        CancellationToken ct = default);
    Task<Guid> SaveRuleAsync(PayrollCommissionItemRule rule, Guid? userId,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCommissionEmployeeException>> ListExceptionsAsync(
        CancellationToken ct = default);
    Task<Guid> SaveExceptionAsync(PayrollCommissionEmployeeException exception,
        Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCommissionCategoryRule>> ListCategoryRulesAsync(
        CancellationToken ct = default);
    Task<Guid> SaveCategoryRuleAsync(PayrollCommissionCategoryRule rule, Guid? userId,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCommissionEmployeeCategoryException>>
        ListCategoryExceptionsAsync(CancellationToken ct = default);
    /// <summary>بنود المرتبات التي تتجاهل نسبة ربح الصنف (تُعامَل 100) — 0302.</summary>
    Task<IReadOnlySet<Guid>> IgnoreProfitItemIdsAsync(CancellationToken ct = default);
    Task<Guid> SaveCategoryExceptionAsync(
        PayrollCommissionEmployeeCategoryException exception, Guid? userId,
        CancellationToken ct = default);
    Task<PayrollCommissionCategoryImpact> PreviewCategoryRuleAsync(Guid categoryId,
        DateOnly effectiveFrom, string revenueBasis, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollBranchAdminRate>> ListBranchAdminRatesAsync(
        CancellationToken ct = default);
    Task<Guid> SaveBranchAdminRateAsync(PayrollBranchAdminRate rate, Guid? userId,
        CancellationToken ct = default);
    Task<bool> DeleteBranchAdminRateAsync(Guid id, CancellationToken ct = default);
    /// <summary>نسبة الإدارة الفعالة لموظف على فرعه في تاريخ — صفر بلا سجل (0291).</summary>
    Task<decimal> BranchAdminPercentAsync(Guid employeeId, Guid branchId, DateOnly asOf,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCommissionCandidate>> ListCandidatesAsync(
        Guid employeeId, Guid? branchId, DateOnly from, DateOnly to, Guid runId,
        string revenueBasis, CancellationToken ct = default);
    Task UpsertEntryAsync(PayrollCommissionEntry entry, CancellationToken ct = default);
    /// <summary>طريقة سياسة بند مرتبات السارية اليوم — null بلا سياسة (ثابت ضمناً).</summary>
    Task<string?> PayrollItemPolicyMethodAsync(Guid payrollItemId,
        CancellationToken ct = default);
    /// <summary>عدد ومبلغ المعلّقات قبل تاريخ لموظف — لتنبيه الدورة بلا حساب.</summary>
    Task<(int Count, decimal Amount)> OldHeldSummaryAsync(Guid employeeId,
        Guid? branchId, DateOnly before, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCommissionEntry>> ListEntriesAsync(string status,
        Guid? branchId, int limit = 500, CancellationToken ct = default);
    Task<bool> SetEntryExcludedAsync(Guid entryId, bool excluded,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollEmployeeExpenseType>> ListExpenseTypesAsync(
        bool activeOnly, CancellationToken ct = default);
    Task<Guid> SaveExpenseTypeAsync(PayrollEmployeeExpenseType type, Guid? userId,
        CancellationToken ct = default);
    Task<PayrollEmployeeExpense> CreateEmployeeExpenseAsync(
        PayrollEmployeeExpenseInput input, Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollEmployeeExpense>> ListEmployeeExpensesAsync(
        Guid? branchId, Guid? employeeId, DateOnly? from, DateOnly? to,
        int limit = 200, CancellationToken ct = default);
    Task<decimal> SessionFeeTotalAsync(Guid employeeId, DateOnly from, DateOnly to,
        CancellationToken ct = default);
}

public sealed partial class PayrollCommissionRepository : IPayrollCommissionRepository
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;

    public PayrollCommissionRepository(IDbConnectionFactory factory,
        SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    public async Task<PayrollCommissionSettings> GetSettingsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollCommissionSettings>(
            new CommandDefinition("""
                SELECT s.is_enabled AS IsEnabled, s.payroll_item_id AS PayrollItemId,
                       i.code AS PayrollItemCode,
                       s.hold_uncollected_enabled AS HoldUncollectedEnabled,
                       s.execution_provider_mode AS ExecutionProviderMode,
                       s.revenue_basis AS RevenueBasis,
                       s.collection_tolerance AS CollectionTolerance,
                       s.session_fee_guard_mode AS SessionFeeGuardMode
                FROM payroll_commission_settings s
                LEFT JOIN payroll_items i ON i.id = s.payroll_item_id
                WHERE s.id = 1
                """, cancellationToken: ct)) ?? new PayrollCommissionSettings();
    }

    public async Task SaveSettingsAsync(PayrollCommissionSettings settings, Guid? userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_commission_settings
                (id, is_enabled, payroll_item_id, hold_uncollected_enabled,
                 execution_provider_mode, revenue_basis, collection_tolerance,
                 session_fee_guard_mode, updated_by, updated_at)
            VALUES (1, @IsEnabled, @PayrollItemId, @HoldUncollectedEnabled,
                    @ExecutionProviderMode, @RevenueBasis, @CollectionTolerance,
                    @SessionFeeGuardMode, @userId, now())
            ON CONFLICT (id) DO UPDATE SET
                is_enabled = EXCLUDED.is_enabled,
                payroll_item_id = EXCLUDED.payroll_item_id,
                hold_uncollected_enabled = EXCLUDED.hold_uncollected_enabled,
                execution_provider_mode = EXCLUDED.execution_provider_mode,
                revenue_basis = EXCLUDED.revenue_basis,
                collection_tolerance = EXCLUDED.collection_tolerance,
                session_fee_guard_mode = EXCLUDED.session_fee_guard_mode,
                updated_by = EXCLUDED.updated_by, updated_at = now()
            """, new
        {
            settings.IsEnabled, settings.PayrollItemId, settings.HoldUncollectedEnabled,
            settings.ExecutionProviderMode, settings.RevenueBasis,
            settings.CollectionTolerance, settings.SessionFeeGuardMode, userId
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollCommissionItemRule>> ListRulesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCommissionItemRule>(
            new CommandDefinition("""
                SELECT r.id AS Id, r.item_id AS ItemId, i.code AS ItemCode,
                       i.name_ar AS ItemNameAr, r.method AS Method,
                       r.quantity_basis AS QuantityBasis,
                       r.profit_percent AS ProfitPercent,
                       r.employee_percent AS EmployeePercent,
                       r.unit_value AS UnitValue, r.max_percent_of_revenue AS MaxPercentOfRevenue,
                       r.payroll_item_id AS PayrollItemId,
                       p.code AS PayrollItemCode,
                       r.is_excluded AS IsExcluded,
                       r.is_active AS IsActive
                FROM payroll_commission_item_rules r
                JOIN items i ON i.id = r.item_id
                LEFT JOIN payroll_items p ON p.id = r.payroll_item_id
                ORDER BY i.code
                """, cancellationToken: ct))).ToList();
    }

    public async Task<Guid> SaveRuleAsync(PayrollCommissionItemRule rule, Guid? userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        // قاعدة واحدة لكل صنف: الحفظ على الصنف نفسه تحديث موضعي.
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_commission_item_rules
                (id, item_id, method, quantity_basis, profit_percent,
                 employee_percent, unit_value, max_percent_of_revenue, payroll_item_id,
                 is_excluded, is_active, created_by, updated_by, updated_at)
            VALUES (@id, @ItemId, @Method, @QuantityBasis, @ProfitPercent,
                    @EmployeePercent, @UnitValue, @MaxPercentOfRevenue, @PayrollItemId,
                    @IsExcluded, @IsActive, @userId, @userId, now())
            ON CONFLICT (item_id) DO UPDATE SET
                method = EXCLUDED.method, quantity_basis = EXCLUDED.quantity_basis,
                profit_percent = EXCLUDED.profit_percent,
                employee_percent = EXCLUDED.employee_percent,
                unit_value = EXCLUDED.unit_value, max_percent_of_revenue = EXCLUDED.max_percent_of_revenue,
                payroll_item_id = EXCLUDED.payroll_item_id,
                is_excluded = EXCLUDED.is_excluded, is_active = EXCLUDED.is_active,
                updated_by = EXCLUDED.updated_by, updated_at = now()
            RETURNING id
            """, new
        {
            id = rule.Id == Guid.Empty ? Guid.CreateVersion7() : rule.Id,
            rule.ItemId, rule.Method, rule.QuantityBasis, rule.ProfitPercent,
            rule.EmployeePercent, rule.UnitValue, rule.MaxPercentOfRevenue,
            rule.PayrollItemId, rule.IsExcluded, rule.IsActive, userId
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollCommissionEmployeeException>> ListExceptionsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCommissionEmployeeException>(
            new CommandDefinition("""
                SELECT x.id AS Id, x.employee_id AS EmployeeId, e.code AS EmployeeCode,
                       e.name_ar AS EmployeeNameAr, x.item_id AS ItemId,
                       i.code AS ItemCode, i.name_ar AS ItemNameAr,
                       x.employee_percent AS EmployeePercent,
                       x.unit_value AS UnitValue, x.max_percent_of_revenue AS MaxPercentOfRevenue,
                       x.is_active AS IsActive
                FROM payroll_commission_employee_exceptions x
                JOIN employees e ON e.id = x.employee_id
                JOIN items i ON i.id = x.item_id
                ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code, i.code
                """, cancellationToken: ct))).ToList();
    }

    public async Task<Guid> SaveExceptionAsync(
        PayrollCommissionEmployeeException exception, Guid? userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_commission_employee_exceptions
                (id, employee_id, item_id, employee_percent, unit_value,
                 max_percent_of_revenue, is_active, created_by, updated_by, updated_at)
            VALUES (@id, @EmployeeId, @ItemId, @EmployeePercent, @UnitValue,
                    @MaxPercentOfRevenue, @IsActive, @userId, @userId, now())
            ON CONFLICT (employee_id, item_id) DO UPDATE SET
                employee_percent = EXCLUDED.employee_percent,
                unit_value = EXCLUDED.unit_value, max_percent_of_revenue = EXCLUDED.max_percent_of_revenue,
                is_active = EXCLUDED.is_active,
                updated_by = EXCLUDED.updated_by, updated_at = now()
            RETURNING id
            """, new
        {
            id = exception.Id == Guid.Empty ? Guid.CreateVersion7() : exception.Id,
            exception.EmployeeId, exception.ItemId, exception.EmployeePercent,
            exception.UnitValue, exception.MaxPercentOfRevenue, exception.IsActive, userId
        }, cancellationToken: ct));
    }
}
