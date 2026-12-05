using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من TreasuryRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class TreasuryRepository
{
    /// <summary>
    /// إصلاح/شبكة أمان: ترحيل المسودات المتبقية على كل شفتات الفرع التي **تم اعتماد مراجعتها**
    /// (يُستخدم زر «ترحيل المسودات المعلّقة» بعد أي خلل سابق) — 0221.
    /// </summary>
    public async Task<int> PostLeftoverDraftsAsync(Guid branchId, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var shiftIds = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT id FROM cashier_shifts
            WHERE branch_id = @branchId AND status = 'closed' AND review_status = 'reviewed'
            ORDER BY opened_at
            """, new { branchId }, tx, cancellationToken: ct))).ToList();

        var posted = 0;
        foreach (var shiftId in shiftIds)
            posted += await PostLeftoverShiftDraftsAsync(connection, tx, shiftId, userId, ct);

        await tx.CommitAsync(ct);
        return posted;
    }
}
