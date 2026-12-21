using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// جلسات التطبيق وبيانات العميل. كل استعلام بيانات مقيّد بـ customerIds القادمة من هوية الجلسة
/// فقط (لا يُقبل أي معرّف من التطبيق)، ولا يعيد ملاحظات داخلية أو تكلفة أو بيانات عملاء آخرين.
/// </summary>
public sealed partial class CustomerAppRepository
{
    public async Task CreateSessionAsync(Guid sessionId, Guid accountId, string tokenHash,
        DateTimeOffset expiresAt, string? ip, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_app_sessions (id, account_id, token_hash, expires_at, ip)
            VALUES (@sessionId, @accountId, @tokenHash, @expiresAt, @ip)
            """, new { sessionId, accountId, tokenHash, expiresAt, ip }, cancellationToken: ct));
    }

    public async Task<CustomerAppIdentity?> GetIdentityAsync(string tokenHash,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<IdentityRow>(new CommandDefinition("""
            UPDATE customer_app_sessions s SET last_seen_at = now()
            FROM customer_app_accounts a
            WHERE s.token_hash = @tokenHash AND a.id = s.account_id
              AND s.revoked_at IS NULL AND s.expires_at > now() AND a.is_active
            RETURNING s.id AS SessionId, a.id AS AccountId, a.phone AS Phone,
                      a.must_change_password AS MustChangePassword
            """, new { tokenHash }, cancellationToken: ct));
        if (row is null) return null;
        var ids = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT l.customer_id FROM customer_app_links l
            JOIN customers c ON c.id = l.customer_id
            WHERE l.account_id = @accountId AND c.is_active
            ORDER BY c.created_at
            """, new { accountId = row.AccountId }, cancellationToken: ct))).ToList();
        return new CustomerAppIdentity
        {
            AccountId = row.AccountId, SessionId = row.SessionId, Phone = row.Phone,
            MustChangePassword = row.MustChangePassword, CustomerIds = ids
        };
    }

    public async Task RevokeSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE customer_app_sessions SET revoked_at = now() WHERE id = @sessionId AND revoked_at IS NULL",
            new { sessionId }, cancellationToken: ct));
    }

    public async Task<string?> GetSettingsJsonAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT config::text FROM customer_app_settings WHERE id = 1", cancellationToken: ct));
    }

    public async Task SaveSettingsJsonAsync(string json, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_app_settings (id, config, updated_at, updated_by)
            VALUES (1, CAST(@json AS jsonb), now(), @userId)
            ON CONFLICT (id) DO UPDATE
            SET config = EXCLUDED.config, updated_at = now(), updated_by = EXCLUDED.updated_by
            """, new { json, userId }, cancellationToken: ct));
    }

    public async Task<string?> GetDisplayNameAsync(IReadOnlyList<Guid> customerIds,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<string?>(new CommandDefinition("""
            SELECT name_ar FROM customers WHERE id = ANY(@ids) ORDER BY created_at LIMIT 1
            """, new { ids = customerIds.ToArray() }, cancellationToken: ct));
    }

    public async Task<IReadOnlyDictionary<Guid, string>> GetBranchNamesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            "SELECT id, name_ar FROM branches", cancellationToken: ct));
        return rows.ToDictionary(r => r.Id, r => r.Name);
    }

    public async Task<IReadOnlyList<CustomerAppSession>> ListSessionsAsync(
        IReadOnlyList<Guid> customerIds, int take, CancellationToken ct = default)
    {
        // الجلسات المنفذة الفعلية: بلا العكسي، وبلا الأصل الذي عُدِّل (يحل محله المعدّل)، وبلا الملغى.
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppSession>(new CommandDefinition("""
            SELECT e.execution_date AS Date, i.name_ar AS ItemName, el.quantity AS Quantity,
                   br.name_ar AS BranchName, CASE WHEN emp.is_senior_management THEN NULL ELSE emp.name_ar END AS EmployeeName
            FROM booking_executions e
            JOIN bookings b ON b.id = e.booking_id
            JOIN booking_execution_lines el ON el.execution_id = e.id
            JOIN items i ON i.id = el.item_id
            LEFT JOIN branches br ON br.id = e.branch_id
            LEFT JOIN employees emp ON emp.id = el.employee_id
            WHERE b.customer_id = ANY(@ids)
              AND e.status IN ('draft', 'posted')
              AND NOT e.is_reversed AND e.execution_type <> 'REVERSAL'
            ORDER BY e.execution_date DESC, e.created_at DESC
            LIMIT @take
            """, new { ids = customerIds.ToArray(), take }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<CustomerAppPayment>> ListPaymentsAsync(
        IReadOnlyList<Guid> customerIds, int take, CancellationToken ct = default)
    {
        // إيصالات القبض الفعلية (المعدّل يحل محل الأصل المعكوس)، والصرف للعميل (استرداد) بالسالب.
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppPayment>(new CommandDefinition("""
            SELECT v.doc_date AS Date, v.doc_no AS DocNo,
                   CASE WHEN v.voucher_type = 'payment' THEN -v.total_amount ELSE v.total_amount END
                       AS Amount,
                   br.name_ar AS BranchName
            FROM vouchers v
            LEFT JOIN branches br ON br.id = v.branch_id
            WHERE v.party_type = 'C' AND v.party_id = ANY(@ids)
              AND v.voucher_type IN ('receipt', 'payment')
              AND v.status IN ('draft', 'posted')
              AND NOT v.is_reversed AND COALESCE(v.receipt_type, 'ORIGINAL') <> 'REVERSAL'
              AND v.total_amount <> 0
            ORDER BY v.doc_date DESC, v.created_at DESC
            LIMIT @take
            """, new { ids = customerIds.ToArray(), take }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<CustomerAppAppointment>> ListUpcomingAppointmentsAsync(
        IReadOnlyList<Guid> customerIds, DateTimeOffset from, int take, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppAppointment>(new CommandDefinition("""
            SELECT a.starts_at AS StartsAt, a.ends_at AS EndsAt, a.status AS Status,
                   br.name_ar AS BranchName, CASE WHEN emp.is_senior_management THEN NULL ELSE emp.name_ar END AS EmployeeName
            FROM appointments a
            LEFT JOIN branches br ON br.id = a.branch_id
            LEFT JOIN employees emp ON emp.id = a.employee_id
            WHERE a.customer_id = ANY(@ids) AND a.is_active AND NOT a.is_leave
              AND a.status IN ('scheduled', 'confirmed') AND a.ends_at >= @from
            ORDER BY a.starts_at
            LIMIT @take
            """, new { ids = customerIds.ToArray(), from, take }, cancellationToken: ct))).ToList();
    }

    private sealed class IdentityRow
    {
        public Guid SessionId { get; set; }
        public Guid AccountId { get; set; }
        public string Phone { get; set; } = "";
        public bool MustChangePassword { get; set; }
    }
}
