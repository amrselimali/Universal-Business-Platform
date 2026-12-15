using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء تقرير الإيرادات من PayrollReportingRepository.</summary>
public sealed partial class PayrollReportingRepository
{
    /// <summary>
    /// خلايا إيراد تقرير الإيرادات: كل مصادر إيراد الشفتات في الفترة
    /// والفرع، مجمعة موظفاً × تصنيف صنف، بنفس أساس إيراد محرك
    /// العمولات المضبوط من الشاشة (صافي افتراضياً، أو إجمالي):
    /// تنفيذ خدمات وأصناف بيعية مباشرة (سطور تنفيذ مسودة ومرحَّلة،
    /// الهدية بلا إيراد كما في تقرير الشفت)، جلسات موظفين، فواتير
    /// بيع مستقلة (سطر الفاتورة المربوط بسطر حجز فوترة لتنفيذ مسجل
    /// أصلاً فيُستبعد منعاً للازدواج)، فروق أسعار تسويات العملاء،
    /// وتحويلات الخدمات بسالبها وموجبها (صافيها صفر). ما لا موظف
    /// مسؤول له يقع في صف «سيلفى» حتى يطابق إجمالي الجدول إيراد
    /// الشفتات. التحميلات والإيصالات تحصيل لا إيراد فلا تدخل هنا،
    /// وتظهر في سطر الإيراد النقدي بمنطق نسبة الإدارة.
    /// </summary>
    public async Task<IReadOnlyList<PayrollRevenueCell>> RevenueCellsAsync(
        Guid? branchId, DateOnly from, DateOnly to, string revenueBasis,
        CancellationToken ct = default)
    {
        var total = string.Equals(revenueBasis, PayrollCommissionRevenueBases.Total,
            StringComparison.OrdinalIgnoreCase);
        string Amount(string alias) => total
            ? $"COALESCE({alias}.total_amount, {alias}.net_amount, 0)"
            : $"COALESCE({alias}.net_amount, {alias}.total_amount, 0)";
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollRevenueCell>(
            new CommandDefinition($$"""
                WITH cells AS (
                    SELECT el.employee_id AS employee_id, el.item_id AS item_id,
                           CASE WHEN bl.operation_type = 'gift' THEN 0::numeric
                                ELSE {{Amount("el")}} END AS revenue
                    FROM booking_execution_lines el
                    JOIN booking_executions be ON be.id = el.execution_id
                    LEFT JOIN booking_lines bl ON bl.id = el.booking_line_id
                    WHERE (@branchId::uuid IS NULL OR be.branch_id = @branchId)
                      AND NOT be.is_reversed
                      AND be.status IN ('draft', 'posted')
                      AND be.execution_date BETWEEN @from AND @to
                    UNION ALL
                    SELECT es.employee_id, es.item_id, {{Amount("es")}}
                    FROM employee_sessions es
                    WHERE (@branchId::uuid IS NULL OR es.branch_id = @branchId)
                      AND es.status <> 'cancelled'
                      AND es.session_date BETWEEN @from AND @to
                    UNION ALL
                    SELECT NULL::uuid, l.item_id, {{Amount("l")}}
                    FROM commercial_document_lines l
                    JOIN commercial_documents d ON d.id = l.document_id
                    WHERE (@branchId::uuid IS NULL OR d.branch_id = @branchId)
                      AND d.doc_type = 'sales_invoice'
                      AND d.status <> 'cancelled'
                      AND l.booking_line_id IS NULL
                      AND d.doc_date BETWEEN @from AND @to
                    UNION ALL
                    SELECT bl.employee_id, l.item_id, l.revenue_adjustment
                    FROM customer_account_settlement_lines l
                    JOIN customer_account_settlements s ON s.id = l.settlement_id
                    LEFT JOIN booking_lines bl ON bl.id = l.booking_line_id
                    WHERE (@branchId::uuid IS NULL OR s.branch_id = @branchId)
                      AND s.doc_date BETWEEN @from AND @to
                    UNION ALL
                    SELECT bl.employee_id, l.item_id, -l.amount
                    FROM service_transfer_lines l
                    JOIN service_transfers t ON t.id = l.transfer_id
                    LEFT JOIN booking_lines bl ON bl.id = l.from_booking_line_id
                    WHERE (@branchId::uuid IS NULL OR t.branch_id = @branchId)
                      AND t.status IN ('draft', 'posted')
                      AND t.doc_date BETWEEN @from AND @to
                    UNION ALL
                    SELECT bl.employee_id, l.item_id, l.amount
                    FROM service_transfer_lines l
                    JOIN service_transfers t ON t.id = l.transfer_id
                    LEFT JOIN booking_lines bl ON bl.id = l.from_booking_line_id
                    WHERE (@branchId::uuid IS NULL OR t.branch_id = @branchId)
                      AND t.status IN ('draft', 'posted')
                      AND t.doc_date BETWEEN @from AND @to
                )
                SELECT c.employee_id AS EmployeeId, emp.code AS EmployeeCode,
                       emp.name_ar AS EmployeeNameAr,
                       emp.manual_sort_code AS ManualSortCode,
                       i.category_id AS CategoryId, cat.code AS CategoryCode,
                       cat.name_ar AS CategoryNameAr,
                       cat.name_en AS CategoryNameEn,
                       SUM(c.revenue) AS Revenue
                FROM cells c
                JOIN items i ON i.id = c.item_id
                LEFT JOIN employees emp ON emp.id = c.employee_id
                LEFT JOIN item_categories cat ON cat.id = i.category_id
                GROUP BY c.employee_id, emp.code, emp.name_ar,
                         emp.manual_sort_code, i.category_id, cat.code,
                         cat.name_ar, cat.name_en
                ORDER BY emp.manual_sort_code ASC NULLS LAST, emp.code, cat.code
                """, new { branchId, from, to }, cancellationToken: ct))).ToList();
    }
}
