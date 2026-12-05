using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من ShiftEditRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class ShiftEditRepository
{
    /// <summary>حذف تسليم نقدية: عكس قيده المُرحَّل (شاملًا العمولة) ثم حذف المستند.</summary>
    private static async Task<ShiftLineDeleteResult> DeleteCashHandoverAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineDeleteInput input,
        Guid userId, CancellationToken ct)
    {
        var doc = await connection.QuerySingleOrDefaultAsync<(Guid Id, Guid BranchId,
            Guid? EntryId)>(new CommandDefinition("""
            SELECT id AS Id, branch_id AS BranchId, journal_entry_id AS EntryId
            FROM cash_handovers WHERE id = @id FOR UPDATE
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        if (doc.Id == Guid.Empty) throw new NotFoundAppException();

        await ReversePostedEntryAsync(connection, tx, doc.EntryId, doc.BranchId,
            "CH-" + doc.Id.ToString("N")[..8], "إلغاء تسليم نقدية", doc.Id, userId, ct);
        await ReverseSourceEntriesAsync(connection, tx, doc.Id, doc.BranchId,
            "CH-" + doc.Id.ToString("N")[..8], "إلغاء تسليم نقدية", userId, ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM cash_handovers WHERE id = @id", new { id = doc.Id }, tx,
            cancellationToken: ct));
        return new ShiftLineDeleteResult { Deleted = true, DocumentDeleted = true };
    }

    private sealed class AdvanceEditRow
    {
        public Guid Id { get; set; }
        public Guid BranchId { get; set; }
        public string? DocNo { get; set; }
        public decimal Amount { get; set; }
        public Guid TreasuryId { get; set; }
        public Guid ChargeAccountId { get; set; }
        public string Status { get; set; } = "";
    }

    private sealed class HandoverEditRow
    {
        public Guid Id { get; set; }
        public Guid BranchId { get; set; }
        public Guid TreasuryId { get; set; }
        public Guid ClearingAccountId { get; set; }
        public decimal Amount { get; set; }
        public decimal CommissionAmount { get; set; }
        public Guid TreasuryAccountId { get; set; }
        public Guid? FeeAccountId { get; set; }
        public bool FollowInShift { get; set; }
    }

    private sealed class ReverseHeadRow
    {
        public Guid JournalId { get; set; }
        public string Status { get; set; } = "";
        public decimal TotalDebit { get; set; }
        public decimal TotalCredit { get; set; }
    }
}
