using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء تقرير الإيرادات من PayrollReportingRepository.</summary>
public sealed partial class PayrollReportingRepository
{
    /// <summary>
    /// خلايا إيراد التنفيذ لتقرير الإيرادات: سطور تنفيذ مرحَّلة (posted
    /// وبلا معكوس) منسوبة لموظف تنفيذ، بتاريخ تنفيذ داخل الفترة وفي
    /// الفرع، مجمعة موظفاً × تصنيف صنف. الإيراد بنفس أساس محرك
    /// العمولات المضبوط من الشاشة (صافي افتراضياً، أو إجمالي).
    /// </summary>
    public async Task<IReadOnlyList<PayrollRevenueCell>> RevenueCellsAsync(
        Guid? branchId, DateOnly from, DateOnly to, string revenueBasis,
        CancellationToken ct = default)
    {
        var revenue = string.Equals(revenueBasis, PayrollCommissionRevenueBases.Total,
            StringComparison.OrdinalIgnoreCase)
            ? "COALESCE(el.total_amount, el.net_amount, 0)"
            : "COALESCE(el.net_amount, el.total_amount, 0)";
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollRevenueCell>(
            new CommandDefinition($"""
                SELECT el.employee_id AS EmployeeId, emp.code AS EmployeeCode,
                       emp.name_ar AS EmployeeNameAr,
                       emp.manual_sort_code AS ManualSortCode,
                       i.category_id AS CategoryId, c.code AS CategoryCode,
                       c.name_ar AS CategoryNameAr, c.name_en AS CategoryNameEn,
                       SUM({revenue}) AS Revenue
                FROM booking_execution_lines el
                JOIN booking_executions be ON be.id = el.execution_id
                JOIN items i ON i.id = el.item_id
                JOIN employees emp ON emp.id = el.employee_id
                LEFT JOIN item_categories c ON c.id = i.category_id
                WHERE el.employee_id IS NOT NULL
                  AND (@branchId::uuid IS NULL OR be.branch_id = @branchId)
                  AND NOT be.is_reversed
                  AND be.status = 'posted'
                  AND be.execution_date BETWEEN @from AND @to
                GROUP BY el.employee_id, emp.code, emp.name_ar,
                         emp.manual_sort_code, i.category_id, c.code,
                         c.name_ar, c.name_en
                ORDER BY emp.manual_sort_code ASC NULLS LAST, emp.code, c.code
                """, new { branchId, from, to }, cancellationToken: ct))).ToList();
    }
}
