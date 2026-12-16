using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تجميعات بنود تقارير المرتبات المحفوظة لكل مستخدم (0310): قراءة
/// تجميعات سطح (سجل/قسيمة) وحفظ مجموعة المستخدم كاملة دفعة واحدة
/// (استبدال ذرّي) حتى يعكس الحفظ الإضافة والتعديل والحذف معاً.
/// </summary>
public interface IPayrollReportGroupingRepository
{
    Task<IReadOnlyList<PayrollReportGrouping>> ListAsync(
        Guid userId, string surface, CancellationToken ct = default);
    Task SaveAsync(Guid userId, string surface,
        IReadOnlyList<PayrollReportGrouping> groups,
        CancellationToken ct = default);
}

public sealed class PayrollReportGroupingRepository
    : IPayrollReportGroupingRepository
{
    private readonly IDbConnectionFactory _factory;
    public PayrollReportGroupingRepository(IDbConnectionFactory factory) =>
        _factory = factory;

    private sealed class Row
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string[] ItemCodes { get; set; } = Array.Empty<string>();
    }

    public async Task<IReadOnlyList<PayrollReportGrouping>> ListAsync(
        Guid userId, string surface, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<Row>(new CommandDefinition("""
            SELECT id AS Id, name AS Name, item_codes AS ItemCodes
            FROM payroll_report_groupings
            WHERE user_id = @userId AND surface = @surface
            ORDER BY sort_order, created_at
            """, new { userId, surface }, cancellationToken: ct));
        return rows.Select(r => new PayrollReportGrouping
        {
            Id = r.Id, Name = r.Name, ItemCodes = r.ItemCodes.ToList()
        }).ToList();
    }

    public async Task SaveAsync(Guid userId, string surface,
        IReadOnlyList<PayrollReportGrouping> groups,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var transaction =
            await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM payroll_report_groupings
            WHERE user_id = @userId AND surface = @surface
            """, new { userId, surface }, transaction, cancellationToken: ct));
        for (var i = 0; i < groups.Count; i++)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_report_groupings
                    (user_id, surface, name, item_codes, sort_order)
                VALUES (@userId, @surface, @name, @itemCodes, @sortOrder)
                """, new
            {
                userId, surface, name = groups[i].Name,
                itemCodes = groups[i].ItemCodes.ToArray(), sortOrder = i
            }, transaction, cancellationToken: ct));
        }
        await transaction.CommitAsync(ct);
    }
}
