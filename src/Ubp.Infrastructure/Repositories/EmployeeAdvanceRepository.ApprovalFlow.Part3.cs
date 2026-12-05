using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من EmployeeAdvanceRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>
    /// الحد المرتبط بالراتب (من payroll_loan_settings — بلا ثوابت في الكود):
    /// المبلغ المطلوب (+ القائم حسب النطاق) ≤ max_months × الراتب الشهري
    /// و≤ max_amount إن حُدِّد. الراتب بنفس نمط الحساب: عقد معتمد متداخل مع
    /// تاريخ الطلب، الأحدث EffectiveFrom؛ وبلا عقد معتمد → رفض
    /// PAYROLL_CONTRACT_NOT_APPROVED. والقائم = متبقي السلف المصروفة
    /// (status='posted' ناقص تسوياتها) + متبقي الجزاءات المفتوحة إن كان
    /// النطاق تراكمياً. وسلفة ثانية قائمة ممنوعة إن كان allow_multiple_open
    /// false.
    /// </summary>
    private static async Task AssertAdvanceLimitAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid employeeId, DateTime docDate, decimal requestedAmount,
        CancellationToken ct)
    {
        var settings = await GetLoanSettingsCoreAsync(connection, tx, ct);

        if (!settings.AllowMultipleOpen)
        {
            var hasOpen = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (
                    SELECT 1 FROM employee_advances a
                    WHERE a.employee_id = @employeeId AND a.status = 'posted'
                      AND a.amount - COALESCE((SELECT SUM(s.amount)
                                               FROM employee_advance_settlements s
                                               WHERE s.advance_id = a.id), 0) > 0.005)
                """, new { employeeId }, tx, cancellationToken: ct));
            if (hasOpen)
                throw new ValidationAppException("validation.advance_multiple_open");
        }

        var contract = await connection.QuerySingleOrDefaultAsync<(decimal Gross,
            decimal? Insurable, bool Approved)>(new CommandDefinition("""
            SELECT gross_salary AS Gross, insurable_salary AS Insurable,
                   is_approved AS Approved
            FROM employee_contracts
            WHERE employee_id = @employeeId
              AND effective_from <= @date
              AND (effective_to IS NULL OR effective_to >= @date)
            ORDER BY effective_from DESC LIMIT 1
            """, new { employeeId, date = docDate.Date }, tx, cancellationToken: ct));
        if (!contract.Approved)
            throw new ValidationAppException("validation.payroll_contract_not_approved");
        var salary = settings.LimitBasis == PayrollLoanLimitBases.Insurable
            ? contract.Insurable ?? contract.Gross
            : contract.Gross;

        var limit = settings.MaxMonths * salary;
        if (settings.MaxAmount is { } cap && cap < limit)
            limit = cap;

        var outstandingAdvances = await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition("""
                SELECT COALESCE(SUM(a.amount - COALESCE((SELECT SUM(s.amount)
                    FROM employee_advance_settlements s
                    WHERE s.advance_id = a.id), 0)), 0)
                FROM employee_advances a
                WHERE a.employee_id = @employeeId AND a.status = 'posted'
                """, new { employeeId }, tx, cancellationToken: ct));
        var outstanding = outstandingAdvances;
        if (settings.LimitScope == PayrollLoanLimitScopes.TotalOutstanding)
        {
            var outstandingPenalties = await connection.ExecuteScalarAsync<decimal>(
                new CommandDefinition("""
                    SELECT COALESCE(SUM(p.amount - COALESCE((SELECT SUM(s.amount)
                        FROM employee_advance_settlements s
                        WHERE s.source_line_id = p.source_line_id), 0)), 0)
                    FROM employee_penalties p
                    WHERE p.employee_id = @employeeId
                    """, new { employeeId }, tx, cancellationToken: ct));
            outstanding += outstandingPenalties;
        }

        var total = requestedAmount + outstanding;
        if (total > limit + 0.005m)
            throw new ValidationAppException("validation.advance_limit_exceeded",
                new Dictionary<string, string>
                {
                    ["limit"] = limit.ToString("N2"),
                    ["requested"] = total.ToString("N2")
                });
    }

    private static async Task<PayrollLoanSettings> GetLoanSettingsCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<PayrollLoanSettings>(
            new CommandDefinition("""
                SELECT max_months AS MaxMonths, max_amount AS MaxAmount,
                       limit_basis AS LimitBasis,
                       allow_multiple_open AS AllowMultipleOpen,
                       limit_scope AS LimitScope,
                       default_installments AS DefaultInstallments,
                       default_every_months AS DefaultEveryMonths,
                       first_due_in_months AS FirstDueInMonths,
                       approval_mode AS ApprovalMode,
                       updated_by AS UpdatedBy, updated_at AS UpdatedAt
                FROM payroll_loan_settings LIMIT 1
                """, transaction: tx, cancellationToken: ct));
        return row ?? PayrollLoanSettings.Defaults();
    }

    private static void ValidateLoanSettings(PayrollLoanSettings settings)
    {
        if (settings.MaxMonths <= 0 || settings.MaxMonths > 100
            || (settings.MaxAmount is { } cap && cap <= 0)
            || !PayrollLoanLimitBases.IsValid(settings.LimitBasis)
            || !PayrollLoanLimitScopes.IsValid(settings.LimitScope)
            || settings.DefaultInstallments is < 1 or > 120
            || settings.DefaultEveryMonths is < 1 or > 12
            || settings.FirstDueInMonths is < 0 or > 12
            || !PayrollLoanApprovalModes.IsValid(settings.ApprovalMode))
            throw new ValidationAppException("validation.loan_settings_invalid");
    }
}
