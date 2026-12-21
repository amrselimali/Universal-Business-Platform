using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;







/// <summary>استعلامات التقارير على جداول المرتبات القائمة (قراءة فقط، بلا تغيير مخطط).</summary>
public interface IPayrollReportingRepository
{
    /// <summary>سجل الدورة؛ includeSeniorManagement للتجميعات الداخلية/القسيمة الذاتية فقط — 0326.</summary>
    Task<IReadOnlyList<PayrollRegisterRow>> RegisterAsync(Guid payrollRunId,
        CancellationToken ct = default, bool includeSeniorManagement = false);
    Task<IReadOnlyList<PayrollPayslipRow>> PayslipAsync(Guid payrollRunId, Guid employeeId,
        CancellationToken ct = default, bool includeSeniorManagement = false);
    Task<IReadOnlyList<PayrollVarianceRow>> VarianceAsync(Guid payrollRunId, Guid? previousRunId,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollTaxAccumulationRow>> TaxAccumulationAsync(DateOnly from, DateOnly to,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollEmployerCostRow>> EmployerCostAsync(Guid payrollRunId,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollAuditRow>> AuditAsync(DateTime fromUtc, DateTime toUtc, int limit = 200,
        CancellationToken ct = default);
    /// <summary>تقرير التأمين لدورة: وعاء وحصص التأمينات الاجتماعية والصحية لكل موظف (بند 13.2).</summary>
    Task<IReadOnlyList<PayrollInsuranceReportRow>> InsuranceAsync(Guid payrollRunId,
        CancellationToken ct = default);
    /// <summary>خلايا إيراد التنفيذ لتقرير الإيرادات: موظف × تصنيف في فترة وفرع.</summary>
    Task<IReadOnlyList<PayrollRevenueCell>> RevenueCellsAsync(Guid? branchId,
        DateOnly from, DateOnly to, string revenueBasis,
        CancellationToken ct = default);
    /// <summary>سطور مصدر خلية موظف × تصنيف واحدة في تقرير الإيرادات.</summary>
    Task<IReadOnlyList<PayrollRevenueDetailLine>> RevenueDetailAsync(Guid? branchId,
        DateOnly from, DateOnly to, string revenueBasis,
        Guid? employeeId, Guid? categoryId, CancellationToken ct = default);
    /// <summary>
    /// سطور القروض والجزاءات كلها (بكل حالاتها) لفرع/موظف اختياريين —
    /// المسدد من تسويات مصدر الخصم نفسه، والأقساط الحية فقط؛ اشتقاق
    /// الحالة وفلترتها في PayrollOutstandingReport.Build.
    /// </summary>
    Task<IReadOnlyList<PayrollOutstandingRow>> OutstandingDeductionsAsync(
        Guid? branchId, Guid? employeeId, DateOnly asOf,
        CancellationToken ct = default);
    /// <summary>تجميع الدفعات حسب طريقة السداد والخزينة والفرع لفترة (0309).</summary>
    Task<IReadOnlyList<PayrollPaymentMethodRow>> PaymentMethodSummaryAsync(
        Guid? branchId, DateOnly from, DateOnly to, CancellationToken ct = default);
}


public sealed partial class PayrollReportingRepository : IPayrollReportingRepository
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;

    public PayrollReportingRepository(IDbConnectionFactory factory,
        SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    public async Task<IReadOnlyList<PayrollRegisterRow>> RegisterAsync(Guid payrollRunId,
        CancellationToken ct = default, bool includeSeniorManagement = false)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollRegisterRow>(new CommandDefinition("""
            SELECT r.employee_id AS EmployeeId, e.code AS Code, e.name_ar AS NameAr,
                   b.name_ar AS BranchName, r.currency_code AS CurrencyCode,
                   r.gross_amount AS GrossAmount, r.deductions_amount AS DeductionsAmount,
                   r.net_amount AS NetAmount, r.calculation_version AS CalculationVersion
            FROM payroll_results r
            JOIN employees e ON e.id = r.employee_id
            LEFT JOIN branches b ON b.id = e.branch_id
            WHERE r.payroll_run_id = @payrollRunId
              AND (@includeSenior OR @canViewSenior OR NOT e.is_senior_management)
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code
            """, new { payrollRunId, includeSenior = includeSeniorManagement,
                canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollPayslipRow>> PayslipAsync(Guid payrollRunId, Guid employeeId,
        CancellationToken ct = default, bool includeSeniorManagement = false)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollPayslipRow>(new CommandDefinition("""
            SELECT d.item_code AS ItemCode, pi.name_ar AS ItemNameAr,
                   pi.name_en AS ItemNameEn, pi.id AS PayrollItemId,
                   d.amount AS Amount, d.formula_reference AS FormulaReference
            FROM payroll_result_details d
            JOIN payroll_results r ON r.id = d.payroll_result_id
            LEFT JOIN payroll_items pi ON pi.code = d.item_code
            WHERE r.payroll_run_id = @payrollRunId AND r.employee_id = @employeeId
              AND (@includeSenior OR @canViewSenior OR NOT EXISTS (SELECT 1 FROM employees se
                    WHERE se.id = @employeeId AND se.is_senior_management))
            ORDER BY pi.manual_sort_code ASC NULLS LAST,
                COALESCE(pi.name_ar, d.item_code), d.item_code
            """, new { payrollRunId, employeeId, includeSenior = includeSeniorManagement,
                canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollVarianceRow>> VarianceAsync(Guid payrollRunId, Guid? previousRunId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollVarianceRow>(new CommandDefinition("""
            WITH current AS (
                SELECT employee_id, net_amount FROM payroll_results WHERE payroll_run_id = @payrollRunId
            ), previous AS (
                SELECT employee_id, net_amount FROM payroll_results
                WHERE payroll_run_id = COALESCE(@previousRunId, (
                    SELECT id FROM payroll_runs
                    WHERE id <> @payrollRunId
                      AND salary_to < (SELECT salary_to FROM payroll_runs WHERE id = @payrollRunId)
                    ORDER BY salary_to DESC LIMIT 1))
            )
            SELECT COALESCE(c.employee_id, p.employee_id) AS EmployeeId, e.code AS Code, e.name_ar AS NameAr,
                   COALESCE(c.net_amount, 0) AS CurrentNet, COALESCE(p.net_amount, 0) AS PreviousNet,
                   COALESCE(c.net_amount, 0) - COALESCE(p.net_amount, 0) AS Difference
            FROM current c
            FULL OUTER JOIN previous p ON p.employee_id = c.employee_id
            JOIN employees e ON e.id = COALESCE(c.employee_id, p.employee_id)
            WHERE (@canViewSenior OR NOT e.is_senior_management)
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code
            """, new { payrollRunId, previousRunId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollTaxAccumulationRow>> TaxAccumulationAsync(DateOnly from, DateOnly to,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxAccumulationRow>(new CommandDefinition("""
            SELECT t.employee_id AS EmployeeId, e.code AS Code, e.name_ar AS NameAr,
                   t.scope_type AS ScopeType, t.taxable_income_ytd AS TaxableIncomeYtd,
                   t.tax_due_ytd AS TaxDueYtd, t.tax_withheld_ytd AS TaxWithheldYtd,
                   t.credit_balance AS CreditBalance
            FROM payroll_tax_balances t
            JOIN employees e ON e.id = t.employee_id
            WHERE (@canViewSenior OR NOT e.is_senior_management)
              AND EXISTS (
                SELECT 1 FROM payroll_tax_transactions x
                WHERE x.tax_balance_id = t.id AND x.created_at::date BETWEEN @from AND @to)
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code
            """, new { from, to, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// سجل تدقيق المرتبات: كل ما يبدأ بـ payroll% + جداول السلف والجزاءات الستة
    /// (0256 — كانت مستبعدة رغم وجود كتابات تدقيق عليها). صفوف journal_entries
    /// الخاصة بقيود السلف/الجزاءات لا تُضمَّن عمداً: journal_entries جدول أستاذ
    /// عام لكل الوحدات، وضمّه كان سيغرق شاشة المرتبات بكل قيود النظام؛ القيد
    /// نفسه يبقى ظاهراً في سجل التدقيق العام باسم journal_entries.
    /// </summary>
    public async Task<IReadOnlyList<PayrollAuditRow>> AuditAsync(DateTime fromUtc, DateTime toUtc,
        int limit = 200, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollAuditRow>(new CommandDefinition("""
            SELECT a.id AS Id, a.table_name AS TableName, a.record_id AS RecordId, a.action AS Action,
                   u.username AS Username, a.new_data ->> 'audit_action' AS AuditAction,
                   a.new_data::text AS NewData, a.created_at AS CreatedAt
            FROM audit_log a
            LEFT JOIN users u ON u.id = a.user_id
            WHERE (a.table_name LIKE 'payroll%'
                   OR a.table_name IN ('employee_advances', 'employee_advance_installments',
                       'employee_advance_settlements', 'employee_advance_linked_accounts',
                       'employee_penalties', 'employee_penalty_installments'))
              AND a.created_at >= @fromUtc AND a.created_at <= @toUtc
            ORDER BY a.id DESC
            LIMIT @limit
            """, new { fromUtc, toUtc, limit = Math.Clamp(limit, 1, 500) }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollEmployerCostRow>> EmployerCostAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollEmployerCostRow>(new CommandDefinition("""
            SELECT r.employee_id AS EmployeeId, e.code AS Code, e.name_ar AS NameAr,
                   r.gross_amount AS GrossAmount,
                   COALESCE((SELECT max(d.amount) FROM payroll_result_details d
                             WHERE d.payroll_result_id = r.id AND d.item_code = 'EMPLOYER_COST'),
                            r.gross_amount) AS EmployerCost,
                   COALESCE((SELECT sum(t.amount) FROM payroll_insurance_transactions t
                             WHERE t.run_id = @payrollRunId AND t.employee_id = r.employee_id
                               AND t.side = 'EMPLOYER'), 0) AS EmployerInsurance,
                   COALESCE((SELECT sum(h.amount) FROM payroll_health_insurance_transactions h
                             WHERE h.run_id = @payrollRunId AND h.employee_id = r.employee_id), 0) AS EmployerHealth
            FROM payroll_results r
            JOIN employees e ON e.id = r.employee_id
            WHERE r.payroll_run_id = @payrollRunId
              AND (@canViewSenior OR NOT e.is_senior_management)
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code
            """, new { payrollRunId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollInsuranceReportRow>> InsuranceAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollInsuranceReportRow>(new CommandDefinition("""
            SELECT r.employee_id AS EmployeeId, e.code AS Code, e.name_ar AS NameAr,
                   r.currency_code AS CurrencyCode,
                   COALESCE(MAX(d.amount) FILTER (WHERE d.item_code = 'INSURABLE_BASE'), 0) AS InsuranceBasis,
                   COALESCE(SUM(d.amount) FILTER (WHERE d.item_code = 'SOCIAL_INSURANCE_EMPLOYEE'), 0)
                       AS SocialEmployee,
                   COALESCE(SUM(d.amount) FILTER (WHERE d.item_code = 'SOCIAL_INSURANCE_EMPLOYER'), 0)
                       AS SocialEmployer,
                   COALESCE(MAX(d.amount) FILTER (WHERE d.item_code = 'HEALTH_INSURANCE_BASE'), 0)
                       AS HealthBasis,
                   COALESCE(SUM(d.amount) FILTER (WHERE d.item_code = 'HEALTH_INSURANCE_EMPLOYEE'), 0)
                       AS HealthEmployee,
                   COALESCE(SUM(d.amount) FILTER (WHERE d.item_code = 'HEALTH_INSURANCE_EMPLOYER'), 0)
                       AS HealthEmployer
            FROM payroll_results r
            JOIN employees e ON e.id = r.employee_id
            LEFT JOIN payroll_result_details d ON d.payroll_result_id = r.id
            WHERE r.payroll_run_id = @payrollRunId
              AND (@canViewSenior OR NOT e.is_senior_management)
            GROUP BY r.employee_id, e.code, e.name_ar, r.currency_code, e.manual_sort_code
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code
            """, new { payrollRunId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }
}
