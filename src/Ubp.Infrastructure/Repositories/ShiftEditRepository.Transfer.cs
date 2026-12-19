using Npgsql;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class ShiftEditRepository
{
    private static async Task<bool> ApplyTransferAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ShiftLineEditInput input, CancellationToken ct)
    {
        if (input.LineId is not { } lineId)
            throw new ValidationAppException("validation.required_fields");
        await ServiceTransferRepository.UpdateDraftLineQuantityAsync(connection, tx, lineId,
            Dec(input.NewValue), ct);
        return true;
    }
}
