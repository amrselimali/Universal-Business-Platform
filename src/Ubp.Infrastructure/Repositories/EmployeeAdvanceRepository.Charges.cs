using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// حركات مالية إضافية من شاشة «سلف وجزاءات الموظفين» (0232): **جزاء** يُحمَّل على حساب علاج
/// الموظف، و**تسوية عجز خزينة** تُحمَّل على حساب عجز الخزينة. كلاهما يُرحَّل **فورًا**.
/// </summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>جزاء موظف: مدين **حساب العلاج** المربوط به / دائن إيرادات الجزاءات — 0232.</summary>
    public async Task<EmployeeChargeResult> CreatePenaltyAsync(EmployeePenaltyInput input,
        Guid userId, CancellationToken ct = default)
    {
        if (input.BranchId == Guid.Empty || input.EmployeeId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.Amount <= 0)
            throw new ValidationAppException("validation.advance_amount");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var debitAccount = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT treatment_account_id FROM employees WHERE id = @id AND is_active",
            new { id = input.EmployeeId }, tx, cancellationToken: ct));
        if (debitAccount is null || debitAccount == Guid.Empty)
            throw new ValidationAppException("validation.employee_treatment_account_missing");

        var creditAccount = input.RevenueAccountId is { } requested && requested != Guid.Empty
            ? requested
            : await ReadDefaultAsync(connection, tx, PostingKeys.EmployeePenaltyRevenue, ct)
              ?? await ReadDefaultAsync(connection, tx, PostingKeys.SalesRevenue, ct)
              ?? throw new ValidationAppException("validation.posting_account_missing",
                  new Dictionary<string, string>
                  { ["key"] = PostingKeys.EmployeePenaltyRevenue, ["module"] = "expenses" });

        var docNo = await NextDocNoAsync(connection, tx, "EMPLOYEE_PENALTY", "PEN",
            input.BranchId, input.DocDate, ct);
        var journalId = await RequireJournalAsync(connection, tx, "general", ct);
        var entryId = await InsertEntryAsync(connection, tx, journalId, input.BranchId,
            input.DocDate, docNo, "employee_penalty",
            $"جزاء موظف {docNo}" + (string.IsNullOrWhiteSpace(input.Notes) ? "" : $" — {input.Notes}"),
            input.Amount, userId, ct);
        await InsertLinesAsync(connection, tx, entryId, input.BranchId, input.DocDate,
            debitAccount.Value, creditAccount, input.Amount, $"جزاء موظف {docNo}", ct);

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        await tx.CommitAsync(ct);

        return new EmployeeChargeResult
        {
            DocNo = docNo, JournalEntryId = entryId, Amount = input.Amount,
            DebitAccountId = debitAccount.Value, CreditAccountId = creditAccount
        };
    }

    /// <summary>تسوية عجز خزينة: مدين حساب عجز الخزينة / دائن الخزينة (أو حساب المقاصة) — 0232.</summary>
    public async Task<EmployeeChargeResult> CreateShortageSettlementAsync(
        TreasuryShortageInput input, Guid userId, CancellationToken ct = default)
    {
        if (input.BranchId == Guid.Empty || input.TreasuryId is not { } treasuryId
            || treasuryId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.Amount <= 0)
            throw new ValidationAppException("validation.advance_amount");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var methodId = await OperatingExpenseRepository.DefaultMethodIdAsync(connection, tx,
            input.TreasuryId!.Value, ct);
        var treasury = await connection.QuerySingleOrDefaultAsync<(Guid AccountId, Guid BranchId,
            bool IsCompanyWide, Guid? ClearingAccountId, Guid? OverShortAccountId)>(
            new CommandDefinition("""
                SELECT t.account_id AS AccountId, t.branch_id AS BranchId,
                       t.is_company_wide AS IsCompanyWide,
                       m.clearing_account_id AS ClearingAccountId,
                       t.over_short_account_id AS OverShortAccountId
                FROM treasuries t
                LEFT JOIN treasury_methods m ON m.id = @methodId AND m.treasury_id = t.id
                WHERE t.id = @treasuryId AND t.is_active
                """, new { treasuryId = input.TreasuryId, methodId }, tx,
                cancellationToken: ct));
        if (treasury.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.treasury_not_found");
        if (!treasury.IsCompanyWide && treasury.BranchId != input.BranchId)
            throw new ValidationAppException("validation.treasury_branch_mismatch");

        var creditAccount = treasury.ClearingAccountId ?? treasury.AccountId;
        Guid debitAccount;
        if (input.ShortageAccountId is { } requestedShortage && requestedShortage != Guid.Empty)
            debitAccount = requestedShortage;
        else if (treasury.OverShortAccountId is { } linked && linked != Guid.Empty)
            debitAccount = linked;
        else
            debitAccount = await ReadDefaultAsync(connection, tx, PostingKeys.CashOverShort, ct)
                ?? throw new ValidationAppException("validation.posting_account_missing",
                    new Dictionary<string, string>
                    { ["key"] = PostingKeys.CashOverShort, ["module"] = "treasury" });

        var docNo = await NextDocNoAsync(connection, tx, "TREASURY_SHORTAGE", "TSH",
            input.BranchId, input.DocDate, ct);
        var journalId = await RequireJournalAsync(connection, tx, "cash", ct);
        var description = $"تسوية عجز خزينة {docNo}" +
                          (string.IsNullOrWhiteSpace(input.Notes) ? "" : $" — {input.Notes}");
        var entryId = await InsertEntryAsync(connection, tx, journalId, input.BranchId,
            input.DocDate, docNo, "treasury_shortage", description, input.Amount, userId, ct);
        await InsertLinesAsync(connection, tx, entryId, input.BranchId, input.DocDate,
            debitAccount, creditAccount, input.Amount, description, ct);

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        await tx.CommitAsync(ct);

        return new EmployeeChargeResult
        {
            DocNo = docNo, JournalEntryId = entryId, Amount = input.Amount,
            DebitAccountId = debitAccount, CreditAccountId = creditAccount
        };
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

    private static async Task InsertLinesAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid entryId, Guid branchId, DateTime date, Guid debitAccount,
        Guid creditAccount, decimal amount, string description, CancellationToken ct) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @debit, @description, @amount, 0, @branchId, @date),
                   (@id2, @entryId, 2, @credit, @description, 0, @amount, @branchId, @date)
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
            debit = debitAccount, credit = creditAccount, description, amount, branchId,
            date = date.Date
        }, tx, cancellationToken: ct));

}
