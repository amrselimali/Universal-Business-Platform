using Dapper;

namespace Ubp.Infrastructure.Repositories;

/// <summary>تسوية يدوية «ضمن المرتب» مرتبطة بدورة وبند — تُجمع فوق مبلغ
/// بندها في احتساب تلك الدورة (حالة تسوية عداد هبة 68.27 على بند جزاءات).</summary>
public sealed record RunPayrollSettlementRow(Guid SettlementId, Guid PayrollItemId,
    decimal Amount, DateOnly SettleDate);

/// <summary>تسوية «ضمن المرتب» مرتبطة بدورة مع دليل دخولها احتسابها:
/// الموظف محسوب فيها أم لا، وبندها مفعّل له أم لا — لفحص ملاحظات الدورة
/// الذي يسمي ما لم يدخل وسببه بالاسم والمبلغ والبند.</summary>
public sealed record RunPayrollSettlementCheckRow(
    Guid SettlementId, Guid EmployeeId, string EmployeeNameAr,
    string? EmployeeNameEn, decimal Amount, DateOnly SettleDate,
    Guid? PayrollItemId, string? ItemCode, string? ItemNameAr,
    string? ItemNameEn, bool ItemActivated, bool EmployeeCalculated);

public sealed partial class PayrollOperationsRepository
{
    /// <summary>
    /// التسويات اليدوية «ضمن المرتب» المرتبطة بهذه الدورة والموظف وبند:
    /// origin='manual' فقط، فاستهلاك المحرك (origin='engine') لا يدخل هنا
    /// لأنه أصلاً خصم الأقساط/الجزاءات المستحقة — بلا ازدواج. المتبقي
    /// المستحق من قسط/جزاء يطرح كل التسويات أصلاً، فالمبلغ هنا هو الخصم
    /// الوحيد لهذه التسوية في الدورة.
    /// </summary>
    public async Task<IReadOnlyList<RunPayrollSettlementRow>> ListRunPayrollSettlementsAsync(
        Guid payrollRunId, Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<RunPayrollSettlementRow>(
            new CommandDefinition("""
                SELECT s.id AS SettlementId, s.payroll_item_id AS PayrollItemId,
                       s.amount AS Amount, s.settle_date AS SettleDate
                FROM employee_advance_settlements s
                WHERE s.payroll_run_id = @payrollRunId
                  AND s.employee_id = @employeeId
                  AND s.method = 'payroll' AND s.origin = 'manual'
                  AND s.payroll_item_id IS NOT NULL
                ORDER BY s.settle_date, s.id
                """, new { payrollRunId, employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// كل التسويات اليدوية «ضمن المرتب» المرتبطة بهذه الدورة — حتى بلا
    /// بند، وحتى لموظف خارج حسابها — مع علمَي دخولها: نتيجة محسوبة
    /// للموظف في الدورة، وبند مفعّل في ملف مرتباته (بنود النظام مفعّلة
    /// دائماً في أساس الحساب فيحسمها الفحص بكودها). استهلاك المحرك
    /// مستبعد كما في قراءة الاحتساب.
    /// </summary>
    public async Task<IReadOnlyList<RunPayrollSettlementCheckRow>>
        ListRunPayrollSettlementChecksAsync(Guid payrollRunId,
            CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<RunPayrollSettlementCheckRow>(
            new CommandDefinition("""
                SELECT s.id AS SettlementId, s.employee_id AS EmployeeId,
                       e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                       s.amount AS Amount, s.settle_date AS SettleDate,
                       s.payroll_item_id AS PayrollItemId,
                       pi.code AS ItemCode, pi.name_ar AS ItemNameAr,
                       pi.name_en AS ItemNameEn,
                       EXISTS (SELECT 1 FROM payroll_employee_items ei
                               WHERE ei.employee_id = s.employee_id
                                 AND ei.payroll_item_id = s.payroll_item_id
                                 AND ei.is_active) AS ItemActivated,
                       EXISTS (SELECT 1 FROM payroll_results r
                               WHERE r.payroll_run_id = @payrollRunId
                                 AND r.employee_id = s.employee_id)
                           AS EmployeeCalculated
                FROM employee_advance_settlements s
                JOIN employees e ON e.id = s.employee_id
                LEFT JOIN payroll_items pi ON pi.id = s.payroll_item_id
                WHERE s.payroll_run_id = @payrollRunId
                  AND s.method = 'payroll' AND s.origin = 'manual'
                ORDER BY e.name_ar, s.settle_date, s.id
                """, new { payrollRunId }, cancellationToken: ct));
        return rows.ToList();
    }
}
