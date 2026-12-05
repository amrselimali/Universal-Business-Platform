using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// حركات مالية إضافية من شاشة «سلف وجزاءات الموظفين» (0232): **جزاء** يُحمَّل على حساب
/// جزاءات الموظفين الافتراضي، و**تسوية عجز خزينة**. كلاهما يُرحَّل **فورًا**، وكلاهما يُدخل
/// صفًا في `employee_penalties` في نفس المعاملة (البند 7 — 0240).
/// </summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>جزاء موظف: مدين **الافتراضي employee_penalties** / دائن إيرادات الجزاءات — 0232، والمدين الافتراضي فقط منذ 0240 (البند 12.1).</summary>
    public async Task<EmployeeChargeResult> CreatePenaltyAsync(EmployeePenaltyInput input,
        Guid userId, CancellationToken ct = default)
    {
        if (input.BranchId == Guid.Empty || input.EmployeeId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.Amount <= 0)
            throw new ValidationAppException("validation.advance_amount");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // المدين = الافتراضي فقط — بلا بديل حساب علاج (البند 12.1).
        var debitAccount = await ReadDefaultAsync(connection, tx, PostingKeys.EmployeePenalties, ct)
            ?? throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                { ["key"] = PostingKeys.EmployeePenalties, ["module"] = "expenses" });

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
        var debitLineId = await InsertLinesAsync(connection, tx, entryId, input.BranchId, input.DocDate,
            debitAccount, creditAccount, input.Amount, $"جزاء موظف {docNo}",
            input.EmployeeId, ct);

        // صف الجزاء في نفس المعاملة — القيد أولاً ثم الصف (البند 7).
        var penaltyId = await InsertPenaltyRowAsync(connection, tx, input.BranchId, docNo, input.DocDate,
            input.EmployeeId, EmployeePenaltyKinds.Normalize(input.Kind), "employee_penalty",
            debitLineId, entryId, debitAccount, creditAccount, input.Amount, input.Notes,
            userId, ct);

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        await tx.CommitAsync(ct);

        return new EmployeeChargeResult
        {
            DocNo = docNo, JournalEntryId = entryId, Amount = input.Amount,
            DebitAccountId = debitAccount, CreditAccountId = creditAccount,
            PenaltyId = penaltyId
        };
    }

    /// <summary>
    /// تسوية عجز خزينة — مساران (البند 12.3 — 0240):
    /// <para>«عجز شفت»: تعيين فقط — صف جزاء نوع shortage على قيد اعتماد الشفت، بلا قيد جديد.</para>
    /// <para>«عجز يدوي»: قيد جديد (مدين الافتراضي employee_penalties / دائن حساب العجز) + صف جزاء في نفس المعاملة.</para>
    /// </summary>
    public async Task<EmployeeChargeResult> CreateShortageSettlementAsync(
        TreasuryShortageInput input, Guid userId, CancellationToken ct = default)
    {
        if (input.BranchId == Guid.Empty || input.TreasuryId is not { } treasuryId
            || treasuryId == Guid.Empty || input.EmployeeId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.Amount <= 0)
            throw new ValidationAppException("validation.advance_amount");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var source = TreasuryShortageSources.Normalize(input.Source);
        if (source == TreasuryShortageSources.Shift)
        {
            if (input.ShiftCashCountId is not { } shiftCashCountId || shiftCashCountId == Guid.Empty)
                throw new ValidationAppException("validation.required_fields");
            var assigned = await AssignShiftShortageAsync(connection, tx, input, treasuryId,
                shiftCashCountId, userId, ct);
            await tx.CommitAsync(ct);
            return assigned;
        }

        var methodId = await OperatingExpenseRepository.DefaultMethodIdAsync(connection, tx,
            treasuryId, ct);
        var treasury = await connection.QuerySingleOrDefaultAsync<(Guid AccountId, Guid BranchId,
            bool IsCompanyWide, Guid? ClearingAccountId, Guid? OverShortAccountId,
            string? ShortageChargeMode, bool Linked)>(
            new CommandDefinition("""
                SELECT t.account_id AS AccountId, t.branch_id AS BranchId,
                       t.is_company_wide AS IsCompanyWide,
                       m.clearing_account_id AS ClearingAccountId,
                       t.over_short_account_id AS OverShortAccountId,
                       t.shortage_charge_mode AS ShortageChargeMode,
                       EXISTS (SELECT 1 FROM treasury_branches tb
                               WHERE tb.treasury_id = t.id
                                 AND tb.branch_id = @branchId) AS Linked
                FROM treasuries t
                LEFT JOIN treasury_methods m ON m.id = @methodId AND m.treasury_id = t.id
                WHERE t.id = @treasuryId AND t.is_active
                """, new { treasuryId, methodId, branchId = input.BranchId }, tx, cancellationToken: ct));
        if (treasury.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.treasury_not_found");
        if (!treasury.IsCompanyWide && treasury.BranchId != input.BranchId && !treasury.Linked)
            throw new ValidationAppException("validation.treasury_branch_mismatch");

        // العجز اليدوي على خزينة بوضع «حساب آخر» لا يدخل دورة الجزاءات — يُرفض.
        if (string.Equals(treasury.ShortageChargeMode, "account", StringComparison.OrdinalIgnoreCase))
            throw new ValidationAppException("validation.treasury_shortage_account_mode");

        // مدين: حساب الجزاءات المربوط في إعدادات الحسابات (يُحمَّل باسم الموظف).
        var debitAccount = await ReadDefaultAsync(connection, tx, PostingKeys.EmployeePenalties, ct)
            ?? throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                { ["key"] = PostingKeys.EmployeePenalties, ["module"] = "expenses" });

        // دائن: حساب عجز الخزينة (المربوط بالخزينة ثم المفتاح الافتراضي).
        Guid creditAccount;
        if (input.ShortageAccountId is { } requestedShortage && requestedShortage != Guid.Empty)
            creditAccount = requestedShortage;
        else if (treasury.OverShortAccountId is { } linked && linked != Guid.Empty)
            creditAccount = linked;
        else
            creditAccount = await ReadDefaultAsync(connection, tx, PostingKeys.CashOverShort, ct)
                ?? throw new ValidationAppException("validation.posting_account_missing",
                    new Dictionary<string, string>
                    { ["key"] = PostingKeys.CashOverShort, ["module"] = "treasury" });

        var docNo = await NextDocNoAsync(connection, tx, "TREASURY_SHORTAGE", "TSH",
            input.BranchId, input.DocDate, ct);
        var journalId = await RequireJournalAsync(connection, tx, "general", ct);
        var description = $"عجز خزينة محمَّل على الموظف {docNo}" +
                          (string.IsNullOrWhiteSpace(input.Notes) ? "" : $" — {input.Notes}");
        var entryId = await InsertEntryAsync(connection, tx, journalId, input.BranchId,
            input.DocDate, docNo, "treasury_shortage", description, input.Amount, userId, ct);
        var debitLineId = await InsertLinesAsync(connection, tx, entryId, input.BranchId, input.DocDate,
            debitAccount, creditAccount, input.Amount, description, input.EmployeeId, ct);

        // صف الجزاء في نفس المعاملة — القيد أولاً ثم الصف (البند 7).
        var penaltyId = await InsertPenaltyRowAsync(connection, tx, input.BranchId, docNo, input.DocDate,
            input.EmployeeId, EmployeePenaltyKinds.Shortage, "treasury_shortage",
            debitLineId, entryId, debitAccount, creditAccount, input.Amount, input.Notes,
            userId, ct);

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        await tx.CommitAsync(ct);

        return new EmployeeChargeResult
        {
            DocNo = docNo, JournalEntryId = entryId, Amount = input.Amount,
            DebitAccountId = debitAccount, CreditAccountId = creditAccount,
            PenaltyId = penaltyId
        };
    }

    /// <summary>
    /// مسار «عجز شفت» (البند 12.3): إسناد عجز شفت معتمَد لموظف — صف جزاء نوع shortage مرتبط
    /// بسطر المدين في قيد الاعتماد، بلا قيد جديد. صف العدّ مقفول (`FOR UPDATE`) لمنع الإسناد
    /// المزدوج؛ والتحقق: خزينة بوضع penalty، والمبلغ مطابق، ولا صف جزاء ولا تسوية على السطر بعد.
    /// </summary>
    private static async Task<EmployeeChargeResult> AssignShiftShortageAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, TreasuryShortageInput input,
        Guid treasuryId, Guid shiftCashCountId, Guid userId, CancellationToken ct)
    {
        var count = await connection.QuerySingleOrDefaultAsync<(Guid Id, decimal? Variance,
            string Status, Guid? JournalEntryId, string? ShortageChargeMode,
            Guid ShiftBranchId, string EntryReference, DateTime EntryDate)>(
            new CommandDefinition("""
                SELECT c.id AS Id, c.variance AS Variance, c.status AS Status,
                       c.journal_entry_id AS JournalEntryId,
                       t.shortage_charge_mode AS ShortageChargeMode,
                       s.branch_id AS ShiftBranchId,
                       je.reference AS EntryReference, je.entry_date AS EntryDate
                FROM shift_cash_counts c
                JOIN treasuries t ON t.id = c.treasury_id
                JOIN cashier_shifts s ON s.id = c.shift_id
                JOIN journal_entries je ON je.id = c.journal_entry_id
                WHERE c.id = @countId AND c.treasury_id = @treasuryId
                FOR UPDATE OF c
                """, new { countId = shiftCashCountId, treasuryId }, tx, cancellationToken: ct));
        if (count.Id == Guid.Empty)
            throw new NotFoundAppException();
        if (count.ShiftBranchId != input.BranchId)
            throw new ValidationAppException("validation.treasury_branch_mismatch");
        if (count.Status != "posted" || count.Variance is null or >= 0
            || count.JournalEntryId is not { } approvalEntryId)
            throw new ValidationAppException("validation.advance_over_settle");
        if (!string.Equals(count.ShortageChargeMode, "penalty", StringComparison.OrdinalIgnoreCase))
            throw new ValidationAppException("validation.treasury_shortage_account_mode");

        var shortage = Math.Round(-count.Variance.Value, 2, MidpointRounding.AwayFromZero);
        if (Math.Round(input.Amount, 2, MidpointRounding.AwayFromZero) != shortage)
            throw new ValidationAppException("validation.advance_over_settle");

        // سطرا قيد الاعتماد: المدين (العجز) والدائن (حساب الخزينة).
        var lines = (await connection.QueryAsync<(Guid Id, Guid AccountId, decimal Debit,
            decimal Credit)>(new CommandDefinition("""
                SELECT id AS Id, account_id AS AccountId, debit AS Debit, credit AS Credit
                FROM journal_entry_lines
                WHERE entry_id = @entryId AND (debit > 0 OR credit > 0)
                ORDER BY line_no
                """, new { entryId = approvalEntryId }, tx, cancellationToken: ct))).ToList();
        var debitLine = lines.FirstOrDefault(l => l.Debit > 0);
        var creditLine = lines.FirstOrDefault(l => l.Credit > 0);
        if (debitLine.Id == Guid.Empty || creditLine.Id == Guid.Empty)
            throw new ValidationAppException("validation.advance_over_settle");

        var alreadyLinked = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM employee_penalties
                           WHERE source_line_id = @lineId)
                OR EXISTS (SELECT 1 FROM employee_advance_settlements
                           WHERE source_line_id = @lineId)
            """, new { lineId = debitLine.Id }, tx, cancellationToken: ct));
        if (alreadyLinked)
            throw new ValidationAppException("validation.advance_over_settle");

        // المدين = الافتراضي employee_penalties (لا حساب قيد الاعتماد التاريخي)؛ والدائن = حساب الخزينة من القيد.
        var debitAccount = await ReadDefaultAsync(connection, tx, PostingKeys.EmployeePenalties, ct)
            ?? throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                { ["key"] = PostingKeys.EmployeePenalties, ["module"] = "expenses" });
        var creditAccount = creditLine.AccountId;

        var penaltyId = await InsertPenaltyRowAsync(connection, tx, input.BranchId, count.EntryReference,
            count.EntryDate, input.EmployeeId, EmployeePenaltyKinds.Shortage, "treasury_shortage",
            debitLine.Id, approvalEntryId, debitAccount, creditAccount, shortage, input.Notes,
            userId, ct);

        return new EmployeeChargeResult
        {
            DocNo = count.EntryReference, JournalEntryId = approvalEntryId, Amount = shortage,
            DebitAccountId = debitAccount, CreditAccountId = creditAccount,
            PenaltyId = penaltyId
        };
    }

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
