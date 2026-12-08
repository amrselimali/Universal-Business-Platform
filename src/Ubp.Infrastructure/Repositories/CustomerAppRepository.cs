using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>حسابات وجلسات وبيانات تطبيق العملاء — 0278.</summary>
public interface ICustomerAppRepository
{
    Task<CustomerAppAccountStatus> GetStatusAsync(Guid customerId, CancellationToken ct = default);
    Task<CustomerAppAccount?> GetAccountByPhoneAsync(string phone, CancellationToken ct = default);
    /// <summary>
    /// يربط سجل العميل بحساب الرقم (ينشئه إن لم يوجد). عند تمرير hash تُعاد كلمة المرور
    /// ويُفتح القفل وتُلغى الجلسات. يعيد معرّف الحساب وهل كان موجودًا.
    /// </summary>
    Task<(Guid AccountId, bool Existed)> ActivateAsync(Guid customerId, string phone,
        string? passwordHash, Guid userId, CancellationToken ct = default);
    Task<bool> SetActiveAsync(Guid accountId, bool active, CancellationToken ct = default);
    Task RecordFailedLoginAsync(Guid accountId, int lockThreshold, TimeSpan lockFor,
        CancellationToken ct = default);
    Task RecordSuccessfulLoginAsync(Guid accountId, CancellationToken ct = default);
    Task ChangePasswordAsync(Guid accountId, string passwordHash, Guid keepSessionId,
        CancellationToken ct = default);

    Task CreateSessionAsync(Guid sessionId, Guid accountId, string tokenHash,
        DateTimeOffset expiresAt, string? ip, CancellationToken ct = default);
    Task<CustomerAppIdentity?> GetIdentityAsync(string tokenHash, CancellationToken ct = default);
    Task RevokeSessionAsync(Guid sessionId, CancellationToken ct = default);

    Task<string?> GetSettingsJsonAsync(CancellationToken ct = default);
    Task SaveSettingsJsonAsync(string json, Guid userId, CancellationToken ct = default);

    Task<string?> GetDisplayNameAsync(IReadOnlyList<Guid> customerIds, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, string>> GetBranchNamesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<CustomerAppSession>> ListSessionsAsync(IReadOnlyList<Guid> customerIds,
        int take, CancellationToken ct = default);
    Task<IReadOnlyList<CustomerAppPayment>> ListPaymentsAsync(IReadOnlyList<Guid> customerIds,
        int take, CancellationToken ct = default);
    Task<IReadOnlyList<CustomerAppAppointment>> ListUpcomingAppointmentsAsync(
        IReadOnlyList<Guid> customerIds, DateTimeOffset from, int take, CancellationToken ct = default);
}

public sealed partial class CustomerAppRepository : ICustomerAppRepository
{
    private readonly IDbConnectionFactory _factory;

    public CustomerAppRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<CustomerAppAccountStatus> GetStatusAsync(Guid customerId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<CustomerAppAccountStatus>(
                   new CommandDefinition("""
            SELECT c.id AS CustomerId, a.phone AS Phone, a.id AS AccountId,
                   COALESCE(a.is_active, false) AS IsActive,
                   COALESCE(a.must_change_password, false) AS MustChangePassword,
                   a.locked_until AS LockedUntil, a.last_login_at AS LastLoginAt,
                   (SELECT count(*)::int FROM customer_app_links x WHERE x.account_id = a.id)
                       AS LinkedCustomers
            FROM customers c
            LEFT JOIN customer_app_links l ON l.customer_id = c.id
            LEFT JOIN customer_app_accounts a ON a.id = l.account_id
            WHERE c.id = @customerId
            """, new { customerId }, cancellationToken: ct))
               ?? new CustomerAppAccountStatus { CustomerId = customerId };
    }

    public async Task<CustomerAppAccount?> GetAccountByPhoneAsync(string phone,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<CustomerAppAccount>(
            new CommandDefinition("""
            SELECT id AS Id, phone AS Phone, password_hash AS PasswordHash,
                   must_change_password AS MustChangePassword, is_active AS IsActive,
                   failed_attempts AS FailedAttempts, locked_until AS LockedUntil
            FROM customer_app_accounts WHERE phone = @phone
            """, new { phone }, cancellationToken: ct));
    }

    public async Task<(Guid AccountId, bool Existed)> ActivateAsync(Guid customerId,
        string phone, string? passwordHash, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // قفل على الرقم حتى لا يُنشأ حسابان لنفس الرقم في نفس اللحظة.
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtext('customer_app:' || @phone))",
            new { phone }, tx, cancellationToken: ct));
        var existing = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM customer_app_accounts WHERE phone = @phone FOR UPDATE",
            new { phone }, tx, cancellationToken: ct));

        Guid accountId;
        if (existing is { } id)
        {
            accountId = id;
            if (passwordHash is not null)
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE customer_app_accounts
                    SET password_hash = @passwordHash, must_change_password = true,
                        is_active = true, failed_attempts = 0, locked_until = NULL,
                        updated_at = now()
                    WHERE id = @id;
                    UPDATE customer_app_sessions SET revoked_at = now()
                    WHERE account_id = @id AND revoked_at IS NULL;
                    """, new { id, passwordHash }, tx, cancellationToken: ct));
            }
        }
        else
        {
            if (passwordHash is null)
                throw new InvalidOperationException("A password is required for a new account.");
            accountId = Guid.CreateVersion7();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO customer_app_accounts (id, phone, password_hash, created_by)
                VALUES (@accountId, @phone, @passwordHash, @userId)
                """, new { accountId, phone, passwordHash, userId }, tx, cancellationToken: ct));
        }

        // سجل العميل يرتبط بحساب واحد: إن كان مربوطًا برقم قديم يُنقل للرقم الحالي.
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM customer_app_links WHERE customer_id = @customerId AND account_id <> @accountId;
            INSERT INTO customer_app_links (account_id, customer_id, created_by)
            VALUES (@accountId, @customerId, @userId)
            ON CONFLICT (account_id, customer_id) DO NOTHING;
            """, new { accountId, customerId, userId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return (accountId, existing is not null);
    }

    public async Task<bool> SetActiveAsync(Guid accountId, bool active, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var changed = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_app_accounts SET is_active = @active, updated_at = now()
            WHERE id = @accountId
            """, new { accountId, active }, cancellationToken: ct));
        if (!active)
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE customer_app_sessions SET revoked_at = now()
                WHERE account_id = @accountId AND revoked_at IS NULL
                """, new { accountId }, cancellationToken: ct));
        return changed > 0;
    }

    public async Task RecordFailedLoginAsync(Guid accountId, int lockThreshold, TimeSpan lockFor,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_app_accounts
            SET failed_attempts = CASE WHEN failed_attempts + 1 >= @lockThreshold
                                       THEN 0 ELSE failed_attempts + 1 END,
                locked_until = CASE WHEN failed_attempts + 1 >= @lockThreshold
                                    THEN now() + make_interval(secs => @seconds)
                                    ELSE locked_until END,
                updated_at = now()
            WHERE id = @accountId
            """, new { accountId, lockThreshold, seconds = lockFor.TotalSeconds },
            cancellationToken: ct));
    }

    public async Task RecordSuccessfulLoginAsync(Guid accountId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_app_accounts
            SET failed_attempts = 0, locked_until = NULL, last_login_at = now()
            WHERE id = @accountId
            """, new { accountId }, cancellationToken: ct));
    }

    public async Task ChangePasswordAsync(Guid accountId, string passwordHash, Guid keepSessionId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_app_accounts
            SET password_hash = @passwordHash, must_change_password = false, updated_at = now()
            WHERE id = @accountId;
            UPDATE customer_app_sessions SET revoked_at = now()
            WHERE account_id = @accountId AND id <> @keepSessionId AND revoked_at IS NULL;
            """, new { accountId, passwordHash, keepSessionId }, cancellationToken: ct));
    }
}
