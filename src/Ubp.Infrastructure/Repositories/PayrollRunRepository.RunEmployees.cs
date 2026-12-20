using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>مستودع دورات المرتبات — جزء تنفيذ الموظفين والإجماليات. الصنف partial: كل جزء مسؤولية واحدة.</summary>
public sealed partial class PayrollRunRepository
{
    public async Task<PayrollRunTotals> GetTotalsAsync(Guid payrollRunId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleAsync<PayrollRunTotals>(new CommandDefinition("""
            SELECT
                (SELECT count(*) FROM payroll_results WHERE payroll_run_id = @payrollRunId) AS EmployeeCount,
                COALESCE((SELECT sum(gross_amount) FROM payroll_results WHERE payroll_run_id = @payrollRunId), 0) AS GrossAmount,
                COALESCE((SELECT sum(deductions_amount) FROM payroll_results WHERE payroll_run_id = @payrollRunId), 0) AS DeductionsAmount,
                COALESCE((SELECT sum(net_amount) FROM payroll_results WHERE payroll_run_id = @payrollRunId), 0) AS NetAmount,
                (SELECT count(*) FROM payroll_run_issues WHERE payroll_run_id = @payrollRunId) AS IssueCount,
                (SELECT count(*) FROM payroll_run_issues
                  WHERE payroll_run_id = @payrollRunId AND is_overridden = false
                    AND severity IN ('critical','blocking')) AS BlockingIssueCount
            """, new { payrollRunId }, cancellationToken: ct));
    }

    public async Task UpsertRunEmployeeAsync(Guid payrollRunId, Guid employeeId, int runSegment,
        string status, Guid? branchId, decimal? workDays, string? engineVersion, string? errorCode,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_run_employees
                (id, run_id, employee_id, run_segment, branch_id, calculation_status,
                 attempts, error_code, engine_version, work_days, calculated_at)
            VALUES (@Id, @RunId, @EmployeeId, @RunSegment, @BranchId, @Status,
                    1, @ErrorCode, @EngineVersion, @WorkDays,
                    CASE WHEN @Status = 'calculated' THEN now() ELSE NULL END)
            ON CONFLICT (run_id, employee_id, run_segment) DO UPDATE SET
                calculation_status = EXCLUDED.calculation_status,
                attempts = payroll_run_employees.attempts + 1,
                error_code = EXCLUDED.error_code,
                engine_version = EXCLUDED.engine_version,
                branch_id = EXCLUDED.branch_id,
                work_days = COALESCE(EXCLUDED.work_days, payroll_run_employees.work_days),
                calculated_at = CASE WHEN EXCLUDED.calculation_status = 'calculated'
                                     THEN now() ELSE payroll_run_employees.calculated_at END,
                updated_at = now()
            """, new
        {
            Id = Guid.NewGuid(), RunId = payrollRunId, EmployeeId = employeeId,
            RunSegment = runSegment <= 0 ? 1 : runSegment, Status = status,
            BranchId = branchId, WorkDays = workDays, EngineVersion = engineVersion,
            ErrorCode = errorCode
        }, cancellationToken: ct));
    }

    public async Task ResetRunEmployeesAsync(Guid payrollRunId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_run_employees
            SET calculation_status = 'pending', error_code = NULL, updated_at = now()
            WHERE run_id = @payrollRunId AND calculation_status <> 'pending'
            """, new { payrollRunId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollRunEmployeeState>> ListRunEmployeesAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollRunEmployeeState>(new CommandDefinition("""
            SELECT re.id AS Id, re.run_id AS RunId, re.employee_id AS EmployeeId,
                   e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr,
                   e.name_en AS EmployeeNameEn,
                   b.name_ar AS BranchNameAr, b.name_en AS BranchNameEn,
                   re.run_segment AS RunSegment,
                   re.branch_id AS BranchId, re.calculation_status AS CalculationStatus,
                   re.attempts AS Attempts, re.error_code AS ErrorCode,
                   re.engine_version AS EngineVersion,
                   re.work_days AS WorkDays, re.calculated_at AS CalculatedAt,
                   re.review_comment AS ReviewComment, re.is_approved AS IsApproved,
                   re.is_overridden AS IsOverridden
            FROM payroll_run_employees re
            LEFT JOIN employees e ON e.id = re.employee_id
            LEFT JOIN branches b ON b.id = COALESCE(e.branch_id, re.branch_id)
            WHERE re.run_id = @payrollRunId
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code, re.run_segment
            """, new { payrollRunId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<PayrollRunEmployeeStats> GetRunEmployeeStatsAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleAsync<PayrollRunEmployeeStats>(new CommandDefinition("""
            SELECT count(*) AS Total,
                   count(*) FILTER (WHERE calculation_status = 'pending') AS Pending,
                   count(*) FILTER (WHERE calculation_status = 'calculating') AS Calculating,
                   count(*) FILTER (WHERE calculation_status = 'calculated') AS Calculated,
                   count(*) FILTER (WHERE calculation_status = 'failed') AS Failed,
                   count(*) FILTER (WHERE calculation_status = 'skipped') AS Skipped
            FROM payroll_run_employees WHERE run_id = @payrollRunId
            """, new { payrollRunId }, cancellationToken: ct));
    }

    public async Task<bool> SetRunEmployeeReviewAsync(Guid payrollRunId, Guid runEmployeeId,
        string? comment, bool? approved, bool? overridden, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_run_employees SET
                review_comment = CASE WHEN @HasComment THEN @Comment ELSE review_comment END,
                is_approved = COALESCE(@Approved, is_approved),
                approved_by = CASE WHEN @Approved IS NULL THEN approved_by
                                   WHEN @Approved THEN @UserId ELSE NULL END,
                approved_at = CASE WHEN @Approved IS NULL THEN approved_at
                                   WHEN @Approved THEN now() ELSE NULL END,
                is_overridden = COALESCE(@Overridden, is_overridden),
                overridden_by = CASE WHEN @Overridden IS NULL THEN overridden_by
                                     WHEN @Overridden THEN @UserId ELSE NULL END,
                overridden_at = CASE WHEN @Overridden IS NULL THEN overridden_at
                                     WHEN @Overridden THEN now() ELSE NULL END,
                updated_at = now()
            WHERE id = @RunEmployeeId AND run_id = @PayrollRunId
            """, new
        {
            PayrollRunId = payrollRunId, RunEmployeeId = runEmployeeId,
            HasComment = comment is not null,
            Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
            Approved = approved, Overridden = overridden, UserId = userId
        }, cancellationToken: ct));
        return affected > 0;
    }
}
