using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// جزء قواعد العمولة على التصنيف واستثناءات الموظفين عليها (0290): قراءة
/// وحفظ فقط، والحسم نفسه في PayrollCommissionResolution داخل المحرك.
/// </summary>
public sealed partial class PayrollCommissionRepository
{
    public async Task<IReadOnlyList<PayrollCommissionCategoryRule>> ListCategoryRulesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCommissionCategoryRule>(
            new CommandDefinition("""
                SELECT r.id AS Id, r.category_id AS CategoryId, c.code AS CategoryCode,
                       c.name_ar AS CategoryNameAr, r.method AS Method,
                       r.quantity_basis AS QuantityBasis,
                       r.profit_percent AS ProfitPercent,
                       r.employee_percent AS EmployeePercent,
                       r.unit_value AS UnitValue, r.max_percent_of_revenue AS MaxPercentOfRevenue,
                       r.payroll_item_id AS PayrollItemId,
                       p.code AS PayrollItemCode,
                       r.is_excluded AS IsExcluded,
                       r.is_active AS IsActive, r.effective_from AS EffectiveFrom
                FROM payroll_commission_category_rules r
                JOIN item_categories c ON c.id = r.category_id
                LEFT JOIN payroll_items p ON p.id = r.payroll_item_id
                ORDER BY c.code
                """, cancellationToken: ct))).ToList();
    }

    public async Task<Guid> SaveCategoryRuleAsync(PayrollCommissionCategoryRule rule,
        Guid? userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        // قاعدة واحدة لكل تصنيف: الحفظ على التصنيف نفسه تحديث موضعي.
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_commission_category_rules
                (id, category_id, method, quantity_basis, profit_percent,
                 employee_percent, unit_value, max_percent_of_revenue, payroll_item_id,
                 is_excluded, is_active, effective_from, created_by, updated_by,
                 updated_at)
            VALUES (@id, @CategoryId, @Method, @QuantityBasis, @ProfitPercent,
                    @EmployeePercent, @UnitValue, @MaxPercentOfRevenue, @PayrollItemId,
                    @IsExcluded, @IsActive, @EffectiveFrom, @userId, @userId, now())
            ON CONFLICT (category_id) DO UPDATE SET
                method = EXCLUDED.method, quantity_basis = EXCLUDED.quantity_basis,
                profit_percent = EXCLUDED.profit_percent,
                employee_percent = EXCLUDED.employee_percent,
                unit_value = EXCLUDED.unit_value, max_percent_of_revenue = EXCLUDED.max_percent_of_revenue,
                payroll_item_id = EXCLUDED.payroll_item_id,
                is_excluded = EXCLUDED.is_excluded, is_active = EXCLUDED.is_active,
                effective_from = EXCLUDED.effective_from,
                updated_by = EXCLUDED.updated_by, updated_at = now()
            RETURNING id
            """, new
        {
            id = rule.Id == Guid.Empty ? Guid.CreateVersion7() : rule.Id,
            rule.CategoryId, rule.Method, rule.QuantityBasis, rule.ProfitPercent,
            rule.EmployeePercent, rule.UnitValue, rule.MaxPercentOfRevenue,
            rule.PayrollItemId, rule.IsExcluded, rule.IsActive,
            rule.EffectiveFrom, userId
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollCommissionEmployeeCategoryException>>
        ListCategoryExceptionsAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCommissionEmployeeCategoryException>(
            new CommandDefinition("""
                SELECT x.id AS Id, x.employee_id AS EmployeeId, e.code AS EmployeeCode,
                       e.name_ar AS EmployeeNameAr, x.category_id AS CategoryId,
                       c.code AS CategoryCode, c.name_ar AS CategoryNameAr,
                       x.employee_percent AS EmployeePercent,
                       x.unit_value AS UnitValue, x.max_percent_of_revenue AS MaxPercentOfRevenue,
                       x.payroll_item_id AS PayrollItemId, p.code AS PayrollItemCode,
                       x.is_active AS IsActive
                FROM payroll_commission_employee_category_exceptions x
                JOIN employees e ON e.id = x.employee_id
                JOIN item_categories c ON c.id = x.category_id
                LEFT JOIN payroll_items p ON p.id = x.payroll_item_id
                ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code, c.code
                """, cancellationToken: ct))).ToList();
    }

    public async Task<Guid> SaveCategoryExceptionAsync(
        PayrollCommissionEmployeeCategoryException exception, Guid? userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_commission_employee_category_exceptions
                (id, employee_id, category_id, employee_percent, unit_value,
                 max_percent_of_revenue, payroll_item_id, is_active, created_by, updated_by,
                 updated_at)
            VALUES (@id, @EmployeeId, @CategoryId, @EmployeePercent, @UnitValue,
                    @MaxPercentOfRevenue, @PayrollItemId, @IsActive, @userId, @userId, now())
            ON CONFLICT (employee_id, category_id) DO UPDATE SET
                employee_percent = EXCLUDED.employee_percent,
                unit_value = EXCLUDED.unit_value, max_percent_of_revenue = EXCLUDED.max_percent_of_revenue,
                payroll_item_id = EXCLUDED.payroll_item_id,
                is_active = EXCLUDED.is_active,
                updated_by = EXCLUDED.updated_by, updated_at = now()
            RETURNING id
            """, new
        {
            id = exception.Id == Guid.Empty ? Guid.CreateVersion7() : exception.Id,
            exception.EmployeeId, exception.CategoryId, exception.EmployeePercent,
            exception.UnitValue, exception.MaxPercentOfRevenue, exception.PayrollItemId,
            exception.IsActive, userId
        }, cancellationToken: ct));
    }

    /// <summary>
    /// أثر قاعدة تصنيف قبل حفظها: سطور التنفيذ المرحّلة غير المعكوسة في
    /// التصنيف من تاريخ السريان، التي لم تدخل دورة معتمدة، مع عدد الموظفين
    /// وإيرادها وعددها المعلّق اليوم في الدفتر (بلا كتابة أي صف).
    /// </summary>
    public async Task<PayrollCommissionCategoryImpact> PreviewCategoryRuleAsync(
        Guid categoryId, DateOnly effectiveFrom, string revenueBasis,
        CancellationToken ct = default)
    {
        var revenue = string.Equals(revenueBasis, PayrollCommissionRevenueBases.Total,
            StringComparison.OrdinalIgnoreCase)
            ? "COALESCE(el.total_amount, el.net_amount, 0)"
            : "COALESCE(el.net_amount, el.total_amount, 0)";
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleAsync<PayrollCommissionCategoryImpact>(
            new CommandDefinition($"""
                WITH lines AS (
                    SELECT el.employee_id AS EmployeeId, {revenue} AS Revenue,
                           e.status AS ExistingStatus
                    FROM booking_execution_lines el
                    JOIN booking_executions be ON be.id = el.execution_id
                    JOIN items i ON i.id = el.item_id
                    LEFT JOIN payroll_commission_entries e
                           ON e.execution_line_id = el.id
                    WHERE i.category_id = @categoryId
                      AND NOT be.is_reversed
                      AND be.status = 'posted'
                      AND be.execution_date >= @effectiveFrom
                      AND (e.id IS NULL OR e.status <> 'included')
                      AND (@canViewSenior OR NOT EXISTS (SELECT 1 FROM employees se
                            WHERE se.id = el.employee_id AND se.is_senior_management))
                )
                SELECT COUNT(*)::int AS LinesCount,
                       COUNT(DISTINCT EmployeeId)::int AS EmployeesCount,
                       COALESCE(SUM(Revenue), 0) AS Revenue,
                       COUNT(*) FILTER (WHERE ExistingStatus = 'held_unlisted')::int
                           AS HeldCount
                FROM lines
                """, new { categoryId, effectiveFrom, canViewSenior = CanViewSenior }, cancellationToken: ct));
    }
}
