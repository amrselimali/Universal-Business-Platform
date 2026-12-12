using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>مساعدات قيد جلسة الموظف: إعادة كتابة المسودة، وقيد الفرق للمُرحَّل — 0280.</summary>
public sealed partial class ShiftEditRepository
{
    /// <summary>إعادة كتابة قيد الجلسة المسودة ليطابق المبالغ الجديدة (مدين موظف/دائن إيراد+ضريبة).</summary>
    private static async Task RewriteSessionEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid entryId, SessionEditRow s, Guid employeeId,
        string employeeName, decimal qty, decimal net, decimal tax, decimal total,
        CancellationToken ct)
    {
        var description = $"جلسة موظف {s.DocNo} — {employeeName} — {s.ItemName} × " +
                          qty.ToString("0.##",
                              System.Globalization.CultureInfo.InvariantCulture);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE journal_entries
            SET description = @description, total_debit = @total, total_credit = @total
            WHERE id = @entryId AND status = 'draft'
            """, new { description, total, entryId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM journal_entry_lines WHERE entry_id = @entryId",
            new { entryId }, tx, cancellationToken: ct));

        var lines = new List<(Guid Account, decimal Debit, decimal Credit, Guid? Employee)>
        {
            (s.AccountId, total, 0, employeeId)
        };
        if (net > 0)
            lines.Add((await NeedAccAsync(connection, tx, PostingKeys.SalesRevenue, ct), 0, net,
                null));
        if (tax > 0)
            lines.Add((await NeedAccAsync(connection, tx, PostingKeys.VatOutput, ct), 0, tax,
                null));

        var lineNo = 0;
        foreach (var line in lines)
        {
            // لا سطر بقيمة صفر (ck_journal_line_amounts).
            if (line.Debit == 0 && line.Credit == 0) continue;
            lineNo++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entry_lines
                    (id, entry_id, line_no, account_id, description, debit, credit,
                     employee_id, branch_id, entry_date)
                SELECT @id, @entryId, @lineNo, @accountId, @description, @debit, @credit,
                       @employeeId, branch_id, entry_date
                FROM journal_entries WHERE id = @entryId
                """, new
            {
                id = Guid.CreateVersion7(), entryId, lineNo, accountId = line.Account,
                description, debit = line.Debit, credit = line.Credit,
                employeeId = line.Employee
            }, tx, cancellationToken: ct));
        }
    }
}
