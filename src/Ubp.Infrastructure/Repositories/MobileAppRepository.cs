using Dapper;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>إعدادات أبلكيشن الموبايل (صف واحد JSON) — 0225.</summary>
public interface IMobileAppRepository
{
    Task<string?> GetConfigJsonAsync(CancellationToken ct = default);
    Task SaveConfigJsonAsync(string json, Guid userId, CancellationToken ct = default);
}

public sealed class MobileAppRepository : IMobileAppRepository
{
    private readonly IDbConnectionFactory _factory;

    public MobileAppRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<string?> GetConfigJsonAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT config::text FROM mobile_app_settings WHERE id = 1", cancellationToken: ct));
    }

    public async Task SaveConfigJsonAsync(string json, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO mobile_app_settings (id, config, updated_at, updated_by)
            VALUES (1, CAST(@json AS jsonb), now(), @userId)
            ON CONFLICT (id) DO UPDATE
            SET config = EXCLUDED.config, updated_at = now(), updated_by = EXCLUDED.updated_by
            """, new { json, userId }, cancellationToken: ct));
    }
}
