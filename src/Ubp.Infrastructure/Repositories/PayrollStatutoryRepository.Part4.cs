using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء التسوية الضريبية السنوية من PayrollStatutoryRepository — تقسيم لسقف 300 سطر.</summary>
public sealed partial class PayrollStatutoryRepository
{
    /// <summary>
    /// أرصدة الضريبة التراكمية للفترة الضريبية (سنوية بعد توحيد الفترة على السنة):
    /// صف لكل (موظف + نطاق + سياسة + معاملة). فلتر الفرع على فرع الموظف نفسه حتى
    /// تظهر أرصدة النطاق الشركي للموظف ضمن فرعه أيضاً.
    /// </summary>
    public async Task<IReadOnlyList<PayrollTaxBalance>> ListTaxBalancesForPeriodAsync(Guid taxPeriodId,
        Guid? branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxBalance>(new CommandDefinition("""
            SELECT b.id AS Id, b.company_id AS CompanyId, b.tax_period_id AS TaxPeriodId,
                   b.employee_id AS EmployeeId, b.national_id AS NationalId, b.scope_type AS ScopeType,
                   b.branch_id AS BranchId,
                   b.policy_id AS PolicyId, b.treatment_id AS TreatmentId,
                   b.taxable_income_ytd AS TaxableIncomeYtd, b.tax_due_ytd AS TaxDueYtd,
                   b.tax_withheld_ytd AS TaxWithheldYtd, b.credit_balance AS CreditBalance,
                   b.last_run_id AS LastRunId, b.row_version AS RowVersion
            FROM payroll_tax_balances b
            JOIN employees e ON e.id = b.employee_id
            WHERE b.tax_period_id = @taxPeriodId
              AND (@branchId IS NULL OR e.branch_id = @branchId)
              AND (@canViewSenior OR NOT e.is_senior_management)
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code,
                     b.scope_type, b.policy_id, b.treatment_id
            """, new { taxPeriodId, branchId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }
}
