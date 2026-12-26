using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من EmployeeAdvanceRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>
    /// تعديل paid_amount لقسط (سلفة أو جزاء) بالمبلغ — يفرّق بين الجدولين بمعرّف القسط.
    /// بلا قسط (جزاء بلا خطة) لا شيء يُحدَّث.
    /// </summary>
    private static async Task ApplyInstallmentPaymentAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction tx, Guid? installmentId, decimal delta, CancellationToken ct)
    {
        if (installmentId is null || delta == 0) return;
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advance_installments
            SET paid_amount = paid_amount + @delta,
                status = CASE WHEN paid_amount + @delta >= amount - 0.005 THEN 'paid'
                              WHEN paid_amount + @delta <= 0.005 THEN 'open'
                              ELSE 'partial' END
            WHERE id = @installmentId
            """, new { installmentId, delta }, tx, cancellationToken: ct));
        if (updated == 1) return;
        updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_penalty_installments
            SET paid_amount = paid_amount + @delta,
                status = CASE WHEN paid_amount + @delta >= amount - 0.005 THEN 'paid'
                              WHEN paid_amount + @delta <= 0.005 THEN 'open'
                              ELSE 'partial' END
            WHERE id = @installmentId
            """, new { installmentId, delta }, tx, cancellationToken: ct));
        if (updated == 0)
            throw new ValidationAppException("validation.installment_not_found");
    }

    public async Task<IReadOnlyList<EmployeeAdvanceLinkedAccount>> ListLinkedAccountsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<EmployeeAdvanceLinkedAccount>(new CommandDefinition("""
            WITH manual AS (
                SELECT la.id, la.account_id, la.employee_id, la.kind, la.notes, la.created_at,
                       acc.code AS account_code, acc.name_ar AS account_name,
                       e.name_ar AS employee_name
                FROM employee_advance_linked_accounts la
                JOIN accounts acc ON acc.id = la.account_id
                LEFT JOIN employees e ON e.id = la.employee_id
                WHERE (@canViewSenior OR e.id IS NULL OR NOT e.is_senior_management)
            ), automatic AS (
                -- حسابات السلف/الجزاءات من إعدادات الحسابات وحسابات العلاج من ملف الموظفين — 0234.
                SELECT pd.account_id,
                       CASE WHEN pd.setting_key = 'employee_penalties' THEN 'penalty'
                            ELSE 'advance' END AS kind
                FROM posting_defaults pd
                WHERE pd.account_id IS NOT NULL
                  AND pd.setting_key IN ('employee_advances', 'employee_penalties')
                UNION ALL
                SELECT e2.treatment_account_id, 'treatment'
                FROM employees e2
                WHERE e2.treatment_account_id IS NOT NULL AND e2.is_active
                  AND (@canViewSenior OR NOT e2.is_senior_management)
                GROUP BY e2.treatment_account_id
            )
            SELECT row_id AS Id, account_id AS AccountId, account_code AS AccountCode,
                   account_name AS AccountName, employee_id AS EmployeeId,
                   employee_name AS EmployeeName, kind AS Kind, notes AS Notes,
                   created_at AS CreatedAt, is_automatic AS IsAutomatic, open_postings AS OpenPostings
            FROM (
                SELECT m.id AS row_id, m.account_id, m.account_code, m.account_name,
                       m.employee_id, m.employee_name, m.kind, m.notes, m.created_at,
                       false AS is_automatic,
                       (SELECT COUNT(*)::int FROM journal_entry_lines l
                        JOIN journal_entries je ON je.id = l.entry_id
                        WHERE l.account_id = m.account_id AND je.status = 'posted'
                          AND COALESCE(je.source_type, '') <> 'employee_advance'
                          AND l.debit > l.credit) AS open_postings
                FROM manual m
                UNION ALL
                SELECT a.account_id, a.account_id, acc.code, acc.name_ar, NULL::uuid,
                       NULL::text, a.kind, NULL::text, now(), true,
                       (SELECT COUNT(*)::int FROM journal_entry_lines l
                        JOIN journal_entries je ON je.id = l.entry_id
                        WHERE l.account_id = a.account_id AND je.status = 'posted'
                          AND COALESCE(je.source_type, '') <> 'employee_advance'
                          AND l.debit > l.credit)
                FROM automatic a
                JOIN accounts acc ON acc.id = a.account_id
                WHERE NOT EXISTS (SELECT 1 FROM employee_advance_linked_accounts la2
                                  WHERE la2.account_id = a.account_id)
            ) rows
            ORDER BY account_code, employee_name
            """, new { canViewSenior = CanViewSenior }, cancellationToken: ct))).ToList();
    }

    public async Task<EmployeeAdvanceLinkedAccount> AddLinkedAccountAsync(
        EmployeeAdvanceLinkedAccountInput input, Guid userId, CancellationToken ct = default)
    {
        if (input.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.Kind is not ("advance" or "treatment"))
            throw new ValidationAppException("validation.required_fields");
        var employeeId = input.EmployeeId is { } employee && employee != Guid.Empty ? employee : (Guid?)null;

        await using var connection = await _factory.OpenAsync(ct);
        var exists = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM employee_advance_linked_accounts
            WHERE account_id = @accountId AND employee_id IS NOT DISTINCT FROM @employeeId
            """, new { accountId = input.AccountId, employeeId }, cancellationToken: ct));
        if (exists is not null)
            throw new ValidationAppException("validation.linked_account_exists");

        var id = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_advance_linked_accounts (id, account_id, employee_id, kind, notes,
                                                          created_by)
            VALUES (@id, @accountId, @employeeId, @kind, @notes, @userId)
            """, new { id, accountId = input.AccountId, employeeId, kind = input.Kind,
            notes = input.Notes, userId }, cancellationToken: ct));

        return (await connection.QuerySingleAsync<EmployeeAdvanceLinkedAccount>(new CommandDefinition("""
            SELECT la.id AS Id, la.account_id AS AccountId, acc.code AS AccountCode,
                   acc.name_ar AS AccountName, la.employee_id AS EmployeeId,
                   e.name_ar AS EmployeeName, la.kind AS Kind, la.notes AS Notes,
                   la.created_at AS CreatedAt, 0 AS OpenPostings
            FROM employee_advance_linked_accounts la
            JOIN accounts acc ON acc.id = la.account_id
            LEFT JOIN employees e ON e.id = la.employee_id
            WHERE la.id = @id
            """, new { id }, cancellationToken: ct)));
    }

    public async Task RemoveLinkedAccountAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var removed = await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM employee_advance_linked_accounts WHERE id = @id", new { id },
            cancellationToken: ct));
        if (removed == 0)
            throw new ValidationAppException("validation.linked_account_not_found");
    }

    private static string NormalizeStatus(string? status) =>
        status is EmployeeAdvanceSettleStatuses.Open or EmployeeAdvanceSettleStatuses.Partial
            or EmployeeAdvanceSettleStatuses.Settled
            ? status
            : EmployeeAdvanceSettleStatuses.All;
}
