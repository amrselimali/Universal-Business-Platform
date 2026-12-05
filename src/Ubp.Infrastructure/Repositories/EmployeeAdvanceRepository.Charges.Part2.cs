using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من EmployeeAdvanceRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>العجوزات المفتوحة لخزينة (البند 12.3): عجز شفت مرحّل بلا صف جزاء ولا تسوية على سطر المدين — من خزائن بوضع penalty فقط.</summary>
    public async Task<IReadOnlyList<OpenShiftShortageRow>> ListOpenShiftShortagesAsync(
        Guid branchId, Guid treasuryId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<OpenShiftShortageRow>(new CommandDefinition("""
            SELECT c.id AS ShiftCashCountId, s.code AS ShiftNo, s.opened_at::date AS ShiftDate,
                   -c.variance AS Amount
            FROM shift_cash_counts c
            JOIN cashier_shifts s ON s.id = c.shift_id
            JOIN treasuries t ON t.id = c.treasury_id
            WHERE c.treasury_id = @treasuryId
              AND s.branch_id = @branchId
              AND c.variance < 0
              AND c.status = 'posted'
              AND c.journal_entry_id IS NOT NULL
              AND t.shortage_charge_mode = 'penalty'
              AND NOT EXISTS (
                  SELECT 1 FROM employee_penalties p
                  WHERE p.source_line_id = (
                      SELECT l.id FROM journal_entry_lines l
                      WHERE l.entry_id = c.journal_entry_id AND l.debit > 0
                      ORDER BY l.line_no LIMIT 1))
              AND NOT EXISTS (
                  SELECT 1 FROM employee_advance_settlements st
                  WHERE st.source_line_id = (
                      SELECT l.id FROM journal_entry_lines l
                      WHERE l.entry_id = c.journal_entry_id AND l.debit > 0
                      ORDER BY l.line_no LIMIT 1))
            ORDER BY s.opened_at, s.code
            """, new { branchId, treasuryId }, cancellationToken: ct));
        return rows.ToList();
    }

    private static async Task<Guid?> ReadDefaultAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string key, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT account_id FROM posting_defaults
            WHERE setting_key = @key AND account_id IS NOT NULL
            """, new { key }, tx, cancellationToken: ct));

    private static async Task<Guid> RequireJournalAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string journalType, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = @journalType AND is_active " +
            "ORDER BY sort_order LIMIT 1", new { journalType }, tx, cancellationToken: ct))
        ?? throw new ValidationAppException("validation.journal_not_found");

    private static async Task<string> NextDocNoAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string documentType, string prefix, Guid branchId, DateTime date,
        CancellationToken ct) =>
        await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number(@documentType::varchar, @branchId::uuid,
                                        @date::date, @prefix::varchar, 6::smallint)
            """, new { documentType, branchId, date = date.Date, prefix }, tx,
            cancellationToken: ct));

    /// <summary>قيد بسطرين (مدين/دائن) — يُرحَّل بعدها فورًا — 0232.</summary>
    private static async Task<Guid> InsertEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid journalId, Guid branchId, DateTime date, string docNo,
        string sourceType, string description, decimal amount, Guid userId, CancellationToken ct)
    {
        var entryId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    @sourceType, @sourceId, @amount, @amount, @userId)
            """, new
        {
            entryId, journalId, branchId, date = date.Date, docNo, description, sourceType,
            sourceId = Guid.CreateVersion7(), amount, userId
        }, tx, cancellationToken: ct));
        return entryId;
    }

    /// <summary>قيد بسطرين (مدين/دائن) — يُرحَّل بعدها فورًا — 0232. يُعيد معرّف سطر المدين (مفتاح ربط صف الجزاء).</summary>
    private static async Task<Guid> InsertLinesAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid entryId, Guid branchId, DateTime date, Guid debitAccount,
        Guid creditAccount, decimal amount, string description, Guid? employeeId,
        CancellationToken ct)
    {
        var debitLineId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, branch_id,
                 entry_date, employee_id)
            VALUES (@id1, @entryId, 1, @debit, @description, @amount, 0, @branchId, @date,
                    @employeeId),
                   (@id2, @entryId, 2, @credit, @description, 0, @amount, @branchId, @date,
                    NULL)
            """, new
        {
            id1 = debitLineId, id2 = Guid.CreateVersion7(), entryId,
            debit = debitAccount, credit = creditAccount, description, amount, branchId,
            date = date.Date, employeeId
        }, tx, cancellationToken: ct));
        return debitLineId;
    }

    /// <summary>
    /// إدخال صف في `employee_penalties` — دالة مساعدة مشتركة لكل مصادر الجزاءات (حوار الجزاء،
    /// تسوية العجز بنوعيه، تنفيذ العلاج) — البند 7. تُستدعى داخل معاملة القيد نفسه.
    /// </summary>
    internal static async Task<Guid> InsertPenaltyRowAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, string? docNo, DateTime docDate, Guid employeeId,
        string kind, string sourceType, Guid? sourceLineId, Guid journalEntryId,
        Guid debitAccountId, Guid? creditAccountId, decimal amount, string? notes, Guid userId,
        CancellationToken ct)
    {
        var penaltyId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_penalties
                (id, branch_id, doc_no, doc_date, employee_id, kind, source_type,
                 source_line_id, journal_entry_id, debit_account_id, credit_account_id,
                 amount, notes, created_by)
            VALUES (@id, @branchId, @docNo, @docDate, @employeeId, @kind, @sourceType,
                    @sourceLineId, @journalEntryId, @debitAccountId, @creditAccountId,
                    @amount, @notes, @userId)
            """, new
        {
            id = penaltyId, branchId, docNo, docDate = docDate.Date, employeeId, kind,
            sourceType, sourceLineId, journalEntryId, debitAccountId, creditAccountId,
            amount, notes, userId
        }, tx, cancellationToken: ct));
        return penaltyId;
    }

    /// <summary>
    /// معرّف سطر المدين لقيد وحساب معيّنين — للمسارات التي يُدخل قيدها دالة مشتركة لا تُرجع
    /// معرّفات السطور (مثل `PostEntryAsync` في PosRepository)؛ يُقرأ بعد الإدخال من القيد نفسه.
    /// </summary>
    internal static async Task<Guid?> FindDebitLineIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid entryId, Guid accountId, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM journal_entry_lines
            WHERE entry_id = @entryId AND account_id = @accountId AND debit > 0
            ORDER BY line_no LIMIT 1
            """, new { entryId, accountId }, tx, cancellationToken: ct));
}
