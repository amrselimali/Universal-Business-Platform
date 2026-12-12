using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>قيد فرق تعديل جلسة مُرحَّلة + حذف الجلسة المسودة — 0280.</summary>
public sealed partial class ShiftEditRepository
{
    /// <summary>قيد فرق تعديل جلسة مُرحَّلة: مدين/دائن حساب الموظف مقابل الإيراد والضريبة.</summary>
    private static async Task PostSessionDifferenceAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, SessionEditRow s, Guid employeeId, decimal deltaNet,
        decimal deltaTax, Guid userId, CancellationToken ct)
    {
        var amount = Math.Round(deltaNet + deltaTax, 2, MidpointRounding.AwayFromZero);
        if (amount == 0) return;

        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'sales' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var entryId = Guid.CreateVersion7();
        var docNo = s.DocNo ?? s.Id.ToString("N")[..8];
        var description = $"فرق تعديل جلسة موظف {docNo}";
        var abs = Math.Abs(amount);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, current_date, @docNo, @description, 'draft',
                    'review_adjustment', @sourceId, @abs, @abs, @userId)
            """, new { entryId, journalId, branchId = s.BranchId, docNo, description,
                sourceId = s.Id, abs, userId }, tx, cancellationToken: ct));

        var increase = amount > 0;
        var lines = new List<(Guid Account, decimal Debit, decimal Credit, Guid? Employee)>();
        void Employee(Guid account, decimal value)
        {
            var v = Math.Abs(value);
            if (v == 0) return;
            lines.Add(increase ? (account, v, 0, employeeId) : (account, 0, v, employeeId));
        }
        void Credit(Guid account, decimal value)
        {
            var v = Math.Abs(value);
            if (v == 0) return;
            lines.Add(increase ? (account, 0, v, null) : (account, v, 0, null));
        }

        Employee(s.AccountId, amount);
        Credit(await NeedAccAsync(connection, tx, PostingKeys.SalesRevenue, ct), deltaNet);
        if (deltaTax != 0)
            Credit(await NeedAccAsync(connection, tx, PostingKeys.VatOutput, ct), deltaTax);

        var lineNo = 0;
        foreach (var line in lines)
        {
            lineNo++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entry_lines
                    (id, entry_id, line_no, account_id, description, debit, credit,
                     employee_id, branch_id, entry_date)
                VALUES (@id, @entryId, @lineNo, @accountId, @description, @debit, @credit,
                        @employeeId, @branchId, current_date)
                """, new
            {
                id = Guid.CreateVersion7(), entryId, lineNo, accountId = line.Account,
                description, debit = line.Debit, credit = line.Credit,
                employeeId = line.Employee, branchId = s.BranchId
            }, tx, cancellationToken: ct));
        }

        if (await ShiftPostingGate.TryDeferAsync(connection, tx, s.BranchId, entryId, ct)) return;
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
    }

    /// <summary>حذف جلسة موظف مسودة (مع قيدها المسودة) من «تعديل بيانات الشفت».</summary>
    private static async Task<ShiftLineDeleteResult> DeleteEmployeeSessionAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineDeleteInput input,
        CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<(Guid Id, string Status,
            Guid? EntryId)>(new CommandDefinition("""
            SELECT id AS Id, status AS Status, journal_entry_id AS EntryId
            FROM employee_sessions WHERE id = @id AND id = @doc FOR UPDATE
            """, new { id = input.LineId ?? input.DocId, doc = input.DocId }, tx,
            cancellationToken: ct));
        if (row.Id == Guid.Empty) throw new NotFoundAppException();
        if (row.Status != EmployeeSessionStatuses.Draft)
            throw new ValidationAppException("validation.shift_delete_not_draft");

        if (row.EntryId is { } entryId)
        {
            var status = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT status FROM journal_entries WHERE id = @id FOR UPDATE",
                new { id = entryId }, tx, cancellationToken: ct));
            if (status is null or not EntryStatuses.Draft)
                throw new ValidationAppException("validation.shift_delete_not_draft");
        }
        await DeleteDraftEntryAsync(connection, tx, row.EntryId, ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM employee_sessions WHERE id = @id", new { id = row.Id }, tx,
            cancellationToken: ct));
        return new ShiftLineDeleteResult { Deleted = true, DocumentDeleted = true };
    }
}
