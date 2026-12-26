using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public partial interface ITreasuryRepository
{
    /// <summary>
    /// مطابقة «الإيراد النقدي × تحصيلات الشفتات» لفرع وفترة: الرقمان من
    /// مصدر واحد فمتطابقان، والمكونات السبعة صفرًا.
    /// </summary>
    Task<CollectionReconciliation> GetCollectionReconciliationAsync(Guid branchId,
        DateTime from, DateTime to, CancellationToken ct = default);
}

/// <summary>
/// بقرار صاحب المشروع 2026-12-26 «الإيراد النقدي» بنفس منطق «تحصيلات
/// الشفتات» حرفيًا، والرقمان يقرآن من المصدر الواحد ShiftCollectionsSql
/// فلا يفترقان مستقبلًا. المطابقة تعرض تطابقهما وتبقي تفكيك المكونات
/// السبعة صفرًا بلا سطور، كما كان ترتيب الشاشة.
/// </summary>
public sealed partial class TreasuryRepository
{
    public async Task<CollectionReconciliation> GetCollectionReconciliationAsync(
        Guid branchId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var total = await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition(ShiftCollectionsSql.PeriodTotalSql(),
                new { branchId, from = from.Date, to = to.Date },
                cancellationToken: ct));
        return new CollectionReconciliation(total, total,
            CollectionReconciliationKeys.All
                .Select(k => new CollectionReconciliationComponent(k, []))
                .ToList());
    }
}
