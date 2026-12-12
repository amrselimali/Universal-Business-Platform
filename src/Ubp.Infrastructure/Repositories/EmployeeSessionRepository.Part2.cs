using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>قيد الجلسة المسودة: مدين حساب الموظف / دائن إيراد + ضريبة — 0280.</summary>
public sealed partial class EmployeeSessionRepository
{
    private static async Task<Guid> WriteEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid shiftId, DateTime date, string docNo,
        Guid sessionId, string employeeName, string itemName, decimal quantity,
        Guid accountId, decimal net, decimal tax, decimal total, Guid employeeId,
        Guid userId, CancellationToken ct)
    {
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'sales' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var entryId = Guid.CreateVersion7();
        var description = $"جلسة موظف {docNo} — {employeeName} — {itemName} × " +
                          quantity.ToString("0.##",
                              System.Globalization.CultureInfo.InvariantCulture);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by, shift_id)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    'employee_session', @sourceId, @total, @total, @userId, @shiftId)
            """, new
        {
            entryId, journalId, branchId, date = date.Date, docNo, description,
            sourceId = sessionId, total, userId, shiftId
        }, tx, cancellationToken: ct));

        var lines = new List<(Guid Account, decimal Debit, decimal Credit, Guid? Employee)>
        {
            (accountId, total, 0, employeeId)
        };
        if (net > 0)
            lines.Add((await NeedAccountAsync(connection, tx, PostingKeys.SalesRevenue, ct),
                0, net, null));
        if (tax > 0)
            lines.Add((await NeedAccountAsync(connection, tx, PostingKeys.VatOutput, ct),
                0, tax, null));

        if (Math.Round(lines.Sum(l => l.Debit) - lines.Sum(l => l.Credit), 2,
                MidpointRounding.AwayFromZero) != 0)
            throw new ValidationAppException("validation.entry_not_balanced");

        var lineNo = 0;
        foreach (var line in lines)
        {
            // لا سطر بقيمة صفر: قيد اليومية يرفض debit+credit = 0 (ck_journal_line_amounts).
            if (line.Debit == 0 && line.Credit == 0) continue;
            lineNo++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entry_lines
                    (id, entry_id, line_no, account_id, description, debit, credit,
                     employee_id, branch_id, entry_date)
                VALUES (@id, @entryId, @lineNo, @accountId, @description, @debit, @credit,
                        @employeeId, @branchId, @date)
                """, new
            {
                id = Guid.CreateVersion7(), entryId, lineNo, accountId = line.Account,
                description, debit = line.Debit, credit = line.Credit,
                employeeId = line.Employee, branchId, date = date.Date
            }, tx, cancellationToken: ct));
        }
        return entryId;
    }
}
