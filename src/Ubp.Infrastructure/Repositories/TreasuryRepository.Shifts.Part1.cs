using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من TreasuryRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class TreasuryRepository
{
    /// <summary>حفظ جدول الفئات النقدية للشفت المفتوحة (يستبدل السابق).</summary>
    public async Task SaveDenominationsAsync(Guid shiftId,
        IReadOnlyList<ShiftDenominationInput> denominations, CancellationToken ct = default)
    {
        foreach (var item in denominations)
        {
            if (item.Denomination <= 0)
                throw new ValidationAppException("validation.denomination_amount");
            if (item.Count < 0)
                throw new ValidationAppException("validation.denomination_count");
        }

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var status = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT status FROM cashier_shifts WHERE id = @shiftId FOR UPDATE",
            new { shiftId }, tx, cancellationToken: ct)) ?? throw new NotFoundAppException();
        if (status != ShiftStatuses.Open)
            throw new ValidationAppException("validation.shift_not_open");

        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM shift_denominations WHERE shift_id = @shiftId", new { shiftId }, tx,
            cancellationToken: ct));

        foreach (var item in denominations)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO shift_denominations (id, shift_id, denomination, count)
                VALUES (@id, @shiftId, @denomination, @count)
                """, new
            {
                id = Guid.CreateVersion7(), shiftId,
                denomination = Math.Round(item.Denomination, 2, MidpointRounding.AwayFromZero),
                item.Count
            }, tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ShiftDenomination>> ListDenominationsAsync(Guid shiftId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await ListDenominationsAsync(connection, shiftId, ct)).ToList();
    }

    private static async Task<IReadOnlyList<ShiftDenomination>> ListDenominationsAsync(
        NpgsqlConnection connection, Guid shiftId, CancellationToken ct,
        NpgsqlTransaction? tx = null) =>
        (await connection.QueryAsync<ShiftDenomination>(new CommandDefinition("""
            SELECT id AS Id, denomination AS Denomination, count AS Count
            FROM shift_denominations WHERE shift_id = @shiftId
            ORDER BY denomination DESC
            """, new { shiftId }, tx, cancellationToken: ct))).ToList();
}
