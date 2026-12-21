using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تقرير تجميع المرتبات حسب طريقة السداد (0309): قراءة فقط من payroll_payments،
/// مجمّعة على الطريقة والخزينة والفرع، بتاريخ الصرف (أو تاريخ الإنشاء للدفعات القديمة).
/// </summary>
public sealed partial class PayrollReportingRepository
{
    public async Task<IReadOnlyList<PayrollPaymentMethodRow>> PaymentMethodSummaryAsync(
        Guid? branchId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollPaymentMethodRow>(new CommandDefinition("""
            SELECT COALESCE(r.branch_id, e.branch_id) AS BranchId, b.name_ar AS BranchName,
                   p.payment_method_code AS MethodCode,
                   COALESCE(m.name_ar, p.payment_method_code) AS MethodName,
                   t.name_ar AS TreasuryName,
                   count(*)::int AS PaymentsCount,
                   COALESCE(sum(p.amount), 0) AS TotalAmount,
                   COALESCE(sum(p.transfer_fee), 0) AS TotalFees
            FROM payroll_payments p
            LEFT JOIN payroll_runs r ON r.id = p.payroll_run_id
            LEFT JOIN employees e ON e.id = p.employee_id
            LEFT JOIN branches b ON b.id = COALESCE(r.branch_id, e.branch_id)
            LEFT JOIN treasuries t ON t.id = p.treasury_id
            LEFT JOIN treasury_methods m
                ON m.treasury_id = p.treasury_id AND m.code = p.payment_method_code
            WHERE COALESCE(p.paid_at, p.created_at)::date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL
                   OR COALESCE(r.branch_id, e.branch_id) = @branchId::uuid)
              AND (@canViewSenior OR e.id IS NULL OR NOT e.is_senior_management)
            GROUP BY 1, 2, 3, 4, 5
            ORDER BY b.name_ar, 4, p.payment_method_code
            """, new { branchId, from, to, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }
}
