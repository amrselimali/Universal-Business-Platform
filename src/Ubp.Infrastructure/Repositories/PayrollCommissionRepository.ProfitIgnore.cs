using Dapper;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// بند المرتبات الذي يتجاهل نسبة ربح الصنف (0302): بند عمولة الإيراد المباشر
/// تُعامَل فيه نسبة ربح الصنف 100، وبند صافي الربح يستخدمها كما هي.
/// </summary>
public sealed partial class PayrollCommissionRepository
{
    public async Task<IReadOnlySet<Guid>> IgnoreProfitItemIdsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var ids = await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT id FROM payroll_items WHERE commission_ignore_profit_percent
            """, cancellationToken: ct));
        return ids.ToHashSet();
    }
}
