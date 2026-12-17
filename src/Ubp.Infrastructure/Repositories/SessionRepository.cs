using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface ISessionRepository
{
    Task<Guid> CreateSessionAsync(Guid userId, Guid? branchId, Guid? refreshTokenId,
        string? ipAddress, DateTimeOffset expiresAt, CancellationToken ct = default);
    Task<UserSession?> GetSessionAsync(Guid id, CancellationToken ct = default);
    /// <summary>جلسة + مستخدم + فروعه ومخازنه في استعلام واحد من قاعدة البيانات
    /// (بلا كاش: كل تحقق يقرأ من مصدر البيانات الوحيد وهو السيرفر).</summary>
    Task<SessionValidationContext?> GetValidationAsync(Guid id, CancellationToken ct = default);
    Task TouchSessionAsync(Guid id, DateTimeOffset expiresAt, CancellationToken ct = default);
    Task SetSessionBranchAsync(Guid id, Guid? branchId, DateTimeOffset expiresAt, CancellationToken ct = default);
    Task RevokeSessionAsync(Guid id, CancellationToken ct = default);
    /// <summary>تحديد فروع الجلسة المختارة (null = كل فروع المستخدم) — 0092.</summary>
    Task SetSessionBranchFilterAsync(Guid id, Guid[]? branchIds, CancellationToken ct = default);
    Task RevokeAllSessionsAsync(Guid userId, CancellationToken ct = default);
}

/// <summary>سياق التحقق من الجلسة مقروءًا دفعة واحدة من قاعدة البيانات.</summary>
public sealed class SessionValidationContext
{
    public required UserSession Session { get; init; }
    public User? User { get; init; }
    public required IReadOnlyList<Guid> BranchIds { get; init; }
    public Guid? DefaultBranchId { get; init; }
    public required IReadOnlyList<Guid> WarehouseIds { get; init; }
}

public sealed class SessionRepository : ISessionRepository
{
    private readonly IDbConnectionFactory _factory;

    public SessionRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<Guid> CreateSessionAsync(Guid userId, Guid? branchId, Guid? refreshTokenId,
        string? ipAddress, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO user_sessions (user_id, branch_id, refresh_token_id, ip_address, expires_at)
            VALUES (@userId, @branchId, @refreshTokenId, CAST(@ipAddress AS inet), @expiresAt)
            RETURNING id
            """;
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(sql,
            new { userId, branchId, refreshTokenId, ipAddress, expiresAt }, cancellationToken: ct));
    }

    public async Task<UserSession?> GetSessionAsync(Guid id, CancellationToken ct = default)
    {
        const string sql = """
            SELECT id AS Id, user_id AS UserId, branch_id AS BranchId, filter_branch_ids AS FilterBranchIds,
                   refresh_token_id AS RefreshTokenId, host(ip_address) AS IpAddress,
                   last_seen_at AS LastSeenAt, expires_at AS ExpiresAt, revoked_at AS RevokedAt,
                   created_at AS CreatedAt
            FROM user_sessions WHERE id = @id
            """;
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<UserSession>(
            new CommandDefinition(sql, new { id }, cancellationToken: ct));
    }

    public async Task<SessionValidationContext?> GetValidationAsync(Guid id,
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT s.id AS SessionId, s.user_id AS UserId, s.branch_id AS SessionBranchId,
                   s.filter_branch_ids AS FilterBranchIds,
                   s.refresh_token_id AS RefreshTokenId, host(s.ip_address) AS IpAddress,
                   s.last_seen_at AS LastSeenAt, s.expires_at AS ExpiresAt,
                   s.revoked_at AS RevokedAt, s.created_at AS SessionCreatedAt,
                   u.id AS UId, u.name AS Name, u.username AS Username,
                   u.password_hash AS PasswordHash, u.is_active AS IsActive,
                   u.language AS Language, u.is_admin AS IsAdmin,
                   u.is_super_admin AS IsSuperAdmin, u.failed_attempts AS FailedAttempts,
                   u.locked_until AS LockedUntil, u.last_login_at AS LastLoginAt,
                   u.must_change_password AS MustChangePassword,
                   u.requires_shift AS RequiresShift,
                   u.created_at AS UserCreatedAt, u.updated_at AS UpdatedAt,
                   u.version AS Version,
                   coalesce((SELECT array_agg(branch_id ORDER BY is_default DESC, branch_id)
                             FROM user_branches WHERE user_id = s.user_id), '{}') AS BranchIds,
                   (SELECT branch_id FROM user_branches WHERE user_id = s.user_id
                    ORDER BY is_default DESC LIMIT 1) AS DefaultBranchId,
                   coalesce((SELECT array_agg(warehouse_id ORDER BY warehouse_id)
                             FROM user_warehouses WHERE user_id = s.user_id), '{}') AS WarehouseIds
            FROM user_sessions s
            LEFT JOIN users u ON u.id = s.user_id
            WHERE s.id = @id
            """;
        await using var connection = await _factory.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<ValidationRow>(
            new CommandDefinition(sql, new { id }, cancellationToken: ct));
        if (row is null) return null;
        return new SessionValidationContext
        {
            Session = new UserSession
            {
                Id = row.SessionId, UserId = row.UserId, BranchId = row.SessionBranchId,
                FilterBranchIds = row.FilterBranchIds, RefreshTokenId = row.RefreshTokenId,
                IpAddress = row.IpAddress, LastSeenAt = row.LastSeenAt,
                ExpiresAt = row.ExpiresAt, RevokedAt = row.RevokedAt,
                CreatedAt = row.SessionCreatedAt
            },
            User = row.UId is null ? null : new User
            {
                Id = row.UId.Value, Name = row.Name, Username = row.Username ?? "",
                PasswordHash = row.PasswordHash ?? "", IsActive = row.IsActive ?? false,
                Language = row.Language ?? "ar", IsAdmin = row.IsAdmin ?? false,
                IsSuperAdmin = row.IsSuperAdmin ?? false,
                FailedAttempts = row.FailedAttempts ?? 0, LockedUntil = row.LockedUntil,
                LastLoginAt = row.LastLoginAt,
                MustChangePassword = row.MustChangePassword ?? false,
                RequiresShift = row.RequiresShift ?? false,
                CreatedAt = row.UserCreatedAt ?? default, UpdatedAt = row.UpdatedAt ?? default,
                Version = row.Version ?? 1
            },
            BranchIds = row.BranchIds ?? Array.Empty<Guid>(),
            DefaultBranchId = row.DefaultBranchId,
            WarehouseIds = row.WarehouseIds ?? Array.Empty<Guid>()
        };
    }

    private sealed class ValidationRow
    {
        public Guid SessionId { get; set; }
        public Guid UserId { get; set; }
        public Guid? SessionBranchId { get; set; }
        public Guid[]? FilterBranchIds { get; set; }
        public Guid? RefreshTokenId { get; set; }
        public string? IpAddress { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset? RevokedAt { get; set; }
        public DateTimeOffset SessionCreatedAt { get; set; }
        public Guid? UId { get; set; }
        public string? Name { get; set; }
        public string? Username { get; set; }
        public string? PasswordHash { get; set; }
        public bool? IsActive { get; set; }
        public string? Language { get; set; }
        public bool? IsAdmin { get; set; }
        public bool? IsSuperAdmin { get; set; }
        public short? FailedAttempts { get; set; }
        public DateTimeOffset? LockedUntil { get; set; }
        public DateTimeOffset? LastLoginAt { get; set; }
        public bool? MustChangePassword { get; set; }
        public bool? RequiresShift { get; set; }
        public DateTimeOffset? UserCreatedAt { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
        public int? Version { get; set; }
        public Guid[]? BranchIds { get; set; }
        public Guid? DefaultBranchId { get; set; }
        public Guid[]? WarehouseIds { get; set; }
    }

    public async Task TouchSessionAsync(Guid id, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE user_sessions SET last_seen_at = now(), expires_at = @expiresAt WHERE id = @id",
            new { id, expiresAt }, cancellationToken: ct));
    }

    public async Task SetSessionBranchAsync(Guid id, Guid? branchId, DateTimeOffset expiresAt,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE user_sessions SET branch_id = @branchId, expires_at = @expiresAt WHERE id = @id",
            new { id, branchId, expiresAt }, cancellationToken: ct));
    }

    public async Task RevokeSessionAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE user_sessions SET revoked_at = now() WHERE id = @id", new { id },
            cancellationToken: ct));
    }

    public async Task SetSessionBranchFilterAsync(Guid id, Guid[]? branchIds,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE user_sessions SET filter_branch_ids = @branchIds WHERE id = @id",
            new { id, branchIds }, cancellationToken: ct));
    }

    public async Task RevokeAllSessionsAsync(Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE user_sessions SET revoked_at = now() WHERE user_id = @userId AND revoked_at IS NULL",
            new { userId }, cancellationToken: ct));
    }
}
