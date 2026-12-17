using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>مستودع دورات المرتبات — جزء الملاحظات والاستعلامات. الصنف partial: كل جزء مسؤولية واحدة.</summary>
public sealed partial class PayrollRunRepository
{
    public async Task<IReadOnlyList<PayrollRunIssue>> ListIssuesAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollRunIssue>(new CommandDefinition("""
            SELECT id AS Id, payroll_run_id AS PayrollRunId, severity AS Severity, code AS Code,
                   message AS Message, message_en AS MessageEn, is_overridden AS IsOverridden,
                   override_reason AS OverrideReason, comment AS Comment, is_approved AS IsApproved
            FROM payroll_run_issues
            WHERE payroll_run_id = @payrollRunId
            ORDER BY CASE severity WHEN 'critical' THEN 0 WHEN 'blocking' THEN 1 WHEN 'warning' THEN 2 ELSE 3 END,
                     code
            """, new { payrollRunId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task AddIssueAsync(PayrollRunIssue issue, CancellationToken ct = default)
    {
        if (issue.Id == Guid.Empty) issue.Id = Guid.NewGuid();
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_run_issues
                (id, payroll_run_id, severity, code, message, message_en, is_overridden,
                 override_reason, comment, is_approved)
            VALUES (@Id, @PayrollRunId, @Severity, @Code, @Message, @MessageEn, @IsOverridden,
                    @OverrideReason, @Comment, @IsApproved)
            """, new
        {
            issue.Id, issue.PayrollRunId, issue.Severity, issue.Code,
            issue.Message, issue.MessageEn, issue.IsOverridden, issue.OverrideReason,
            issue.Comment, issue.IsApproved
        }, cancellationToken: ct));
    }

    public async Task ClearIssuesAsync(Guid payrollRunId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_run_issues WHERE payroll_run_id = @payrollRunId AND is_overridden = false",
            new { payrollRunId }, cancellationToken: ct));
    }

    public async Task<bool> OverrideIssueAsync(Guid issueId, string reason, Guid userId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("An override reason is required.", nameof(reason));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_run_issues
            SET is_overridden = true, override_reason = @reason, overridden_by = @userId
            WHERE id = @issueId AND is_overridden = false
            """, new { issueId, reason, userId }, cancellationToken: ct)) == 1;
    }

    /// <summary>حفظ تعليق الملاحظة (0311) — نص فارغ يمسح التعليق.</summary>
    public async Task<bool> SetIssueCommentAsync(Guid issueId, string? comment,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_run_issues SET comment = NULLIF(TRIM(@comment), '') WHERE id = @issueId
            """, new { issueId, comment }, cancellationToken: ct)) == 1;
    }

    /// <summary>موافقة على الملاحظة أو إلغاؤها (0311) — الموافقة تُغلقها مثل التجاوز.</summary>
    public async Task<bool> SetIssueApprovedAsync(Guid issueId, bool approved, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_run_issues
               SET is_approved = @approved,
                   approved_by = CASE WHEN @approved THEN @userId END,
                   approved_at = CASE WHEN @approved THEN now() END
             WHERE id = @issueId
            """, new { issueId, approved, userId }, cancellationToken: ct)) == 1;
    }

    public async Task<PayrollResult?> GetResultAsync(Guid payrollRunId, Guid employeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollResult>(new CommandDefinition("""
            SELECT id AS Id, payroll_run_id AS PayrollRunId, employee_id AS EmployeeId,
                   currency_code AS CurrencyCode, gross_amount AS GrossAmount,
                   deductions_amount AS DeductionsAmount, net_amount AS NetAmount,
                   calculation_version AS CalculationVersion
            FROM payroll_results WHERE payroll_run_id = @payrollRunId AND employee_id = @employeeId
            """, new { payrollRunId, employeeId }, cancellationToken: ct));
    }

    public async Task<bool> HasApprovedSettlementForRunAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1 FROM payroll_final_settlements s
                JOIN payroll_results r ON r.employee_id = s.employee_id
                WHERE r.payroll_run_id = @payrollRunId AND s.status = 'approved')
            """, new { payrollRunId }, cancellationToken: ct));
    }

    public async Task<PostedRunCover?> FindPostedRunForEmployeeMonthAsync(Guid employeeId,
        DateOnly terminationDate, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PostedRunCover>(new CommandDefinition("""
            SELECT r.id AS RunId, r.status AS Status, res.net_amount AS NetAmount,
                   COALESCE((SELECT SUM(p.amount) FROM payroll_payments p
                             WHERE p.payroll_run_id = r.id AND p.employee_id = @employeeId), 0) AS PaidTotal
            FROM payroll_runs r
            JOIN payroll_results res ON res.payroll_run_id = r.id AND res.employee_id = @employeeId
            WHERE r.status IN ('posted', 'partially_paid', 'paid', 'closed')
              AND @terminationDate BETWEEN r.salary_from AND r.salary_to
            ORDER BY r.salary_to DESC
            LIMIT 1
            """, new { employeeId, terminationDate }, cancellationToken: ct));
    }
}
