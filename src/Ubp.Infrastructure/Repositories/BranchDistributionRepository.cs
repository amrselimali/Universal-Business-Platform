using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// توزيع على الفروع — 0371: مبلغ سلفة/جزاء/مصروف مرحّل منصرف من فرع واحد
/// يُوزَّع بمبالغ محددة على فروع أخرى عبر حساب الوسيط بين الفروع المربوط
/// في إعدادات الربط (inter_branch_clearing). قيود تسوية جديدة مرحّلة فوراً
/// كقيود عامة بتاريخ التوزيع، بلا حركة خزينة ولا بوابة شفت، ولا تعديل على
/// المستند أو القيد الأصلي. سطر «على مرتب» ينشئ سلفة قسط واحد مصدرها
/// الوسيط، وسطر «على حساب» يحمّل الحساب المختار بفرع الهدف.
/// </summary>
public interface IBranchDistributionRepository
{
    Task<BranchDistributionPreview> PreviewAsync(string sourceType, Guid sourceId,
        CancellationToken ct = default);
    Task<BranchDistributionResult> ExecuteAsync(BranchDistributionInput input, Guid userId,
        CancellationToken ct = default);
}

public sealed class BranchDistributionRepository : IBranchDistributionRepository
{
    private readonly IDbConnectionFactory _factory;
    public BranchDistributionRepository(IDbConnectionFactory factory) => _factory = factory;

    private sealed record SourceInfo(
        Guid BranchId, string? BranchName, string? DocNo, string? Label,
        decimal Available, decimal AlreadyDistributed, Guid? EmployeeId,
        IReadOnlyList<(Guid AccountId, decimal Basis)> CreditBasis);

    public async Task<BranchDistributionPreview> PreviewAsync(string sourceType, Guid sourceId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var source = await LoadSourceAsync(connection, tx, sourceType, sourceId, false, ct);
        var clearing = await LoadClearingAsync(connection, tx, ct);
        await tx.CommitAsync(ct);
        return new BranchDistributionPreview
        {
            SourceType = sourceType, SourceId = sourceId,
            SourceBranchId = source.BranchId, SourceBranchName = source.BranchName,
            SourceDocNo = source.DocNo, SourceLabel = source.Label,
            AvailableAmount = source.Available,
            AlreadyDistributed = source.AlreadyDistributed,
            ClearingAccountLinked = clearing is not null,
            ClearingAccountName = clearing?.Name
        };
    }

    public async Task<BranchDistributionResult> ExecuteAsync(BranchDistributionInput input,
        Guid userId, CancellationToken ct = default)
    {
        ValidateLines(input);
        var total = Math.Round(input.TotalAmount, 2, MidpointRounding.AwayFromZero);
        var date = input.DistributionDate.Date;

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // قفل صف الأصل أثناء الحفظ: منع توزيعين متزامنين فوق المتبقي.
        var source = await LoadSourceAsync(connection, tx, input.SourceType, input.SourceId,
            true, ct);
        if (total > source.Available + 0.005m)
            throw new ValidationAppException("validation.branch_distribution_over");

        var clearing = await LoadClearingAsync(connection, tx, ct)
            ?? throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                {
                    ["key"] = PostingKeys.InterBranchClearing, ["module"] = "accounting"
                });
        await AssertAccountChargeableAsync(connection, tx, clearing.Id, ct);

        // تاريخ التوزيع لا يقع في فترة مقفلة لفرع الأصل أو أي فرع هدف.
        await AssertPeriodOpenAsync(connection, tx, date, source.BranchId, ct);
        foreach (var branchId in input.Lines.Select(l => l.BranchId).Distinct())
            await AssertPeriodOpenAsync(connection, tx, date, branchId, ct);

        // تحقق سطور الهدف قبل أي كتابة.
        Guid? advancesAccount = null;
        foreach (var line in input.Lines)
        {
            if (line.ChargeType == BranchDistributionChargeTypes.Account)
                await AssertAccountChargeableAsync(connection, tx, line.AccountId!.Value, ct);
            else
            {
                await AssertEmployeeEligibleAsync(connection, tx, line.EmployeeId!.Value,
                    line.BranchId, date, ct);
                advancesAccount ??= await LoadDefaultAccountAsync(connection, tx,
                    PostingKeys.EmployeeAdvances, ct)
                    ?? throw new ValidationAppException("validation.posting_account_missing",
                        new Dictionary<string, string>
                        {
                            ["key"] = PostingKeys.EmployeeAdvances, ["module"] = "expenses"
                        });
            }
        }
        if (advancesAccount is { } chargeAccount)
            await AssertAccountChargeableAsync(connection, tx, chargeAccount, ct);

        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('BRANCH_DISTRIBUTION'::varchar, @branchId::uuid,
                                        @date::date, 'BDT'::varchar, 6::smallint)
            """, new { branchId = source.BranchId, date }, tx, cancellationToken: ct));
        var distributionId = Guid.CreateVersion7();
        var description = $"توزيع على الفروع {docNo}";

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO branch_distributions
                (id, doc_no, source_type, source_id, source_branch_id, distribution_date,
                 total_amount, clearing_account_id, notes, created_by)
            VALUES (@distributionId, @docNo, @sourceType, @sourceId, @branchId, @date,
                    @total, @clearingId, @notes, @userId)
            """, new { distributionId, docNo, sourceType = input.SourceType,
                sourceId = input.SourceId, branchId = source.BranchId, date, total,
                clearingId = clearing.Id, notes = input.Notes, userId }, tx,
            cancellationToken: ct));

        // قيد تسوية الأصل بفرع الأصل: مدين الوسيط / دائن حساب الأصل
        // (حسابات سطور المصروف بنسبها عند تعددها).
        var creditLines = AllocateCredits(source.CreditBasis, total);
        var sourceJournalId = await CreateJournalAsync(connection, tx, source.BranchId, date,
            docNo, description, distributionId, userId, ct,
            new[] { (clearing.Id, total, 0m) }
                .Concat(creditLines.Select(c => (c.AccountId, 0m, c.Amount))).ToList());

        // تخفيض متبقي السلفة/الجزاء بتسوية «على حساب» الوسيط، بنفس آلية
        // التسوية القائمة فلا يتكرر الخصم من مرتب صاحب الأصل.
        Guid? settlementId = null;
        if (input.SourceType is BranchDistributionSources.Advance
            or BranchDistributionSources.Penalty)
        {
            settlementId = Guid.CreateVersion7();
            var settleDocNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
                SELECT next_document_number('EMP_ADV_SETTLE'::varchar, @branchId::uuid,
                                            @date::date, 'ADS'::varchar, 6::smallint)
                """, new { branchId = source.BranchId, date }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_advance_settlements
                    (id, doc_no, branch_id, employee_id, advance_id, source_line_id,
                     settle_date, amount, method, offset_account_id, credit_account_id,
                     journal_entry_id, notes, created_by)
                VALUES (@settlementId, @settleDocNo, @branchId, @employeeId, @advanceId,
                        @sourceLineId, @date, @total, 'account', @clearingId,
                        @creditAccountId, @sourceJournalId, @notes, @userId)
                """, new { settlementId, settleDocNo, branchId = source.BranchId,
                    employeeId = source.EmployeeId,
                    advanceId = input.SourceType == BranchDistributionSources.Advance
                        ? input.SourceId : (Guid?)null,
                    sourceLineId = input.SourceType == BranchDistributionSources.Penalty
                        ? input.SourceId : (Guid?)null,
                    date, total, clearingId = clearing.Id,
                    creditAccountId = creditLines[0].AccountId, sourceJournalId,
                    notes = description, userId }, tx, cancellationToken: ct));
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE branch_distributions
            SET source_journal_entry_id = @sourceJournalId, settlement_id = @settlementId
            WHERE id = @distributionId
            """, new { sourceJournalId, settlementId, distributionId }, tx,
            cancellationToken: ct));

        var createdAdvances = new List<Guid>();
        var journalIds = new List<Guid> { sourceJournalId };
        var lineNo = 0;
        foreach (var line in input.Lines)
        {
            lineNo++;
            var amount = Math.Round(line.Amount, 2, MidpointRounding.AwayFromZero);
            var lineId = Guid.CreateVersion7();
            Guid? createdAdvanceId = null;
            Guid debitAccount;
            if (line.ChargeType == BranchDistributionChargeTypes.Account)
            {
                debitAccount = line.AccountId!.Value;
            }
            else
            {
                // سلفة قسط واحد مصدرها الوسيط: مدين سلف الموظفين / دائن الوسيط،
                // بلا نقدية جديدة وبلا حد سلف (تحويل تحميل لا صرف جديد).
                debitAccount = advancesAccount!.Value;
                createdAdvanceId = Guid.CreateVersion7();
                var advanceDocNo = await connection.ExecuteScalarAsync<string>(
                    new CommandDefinition("""
                        SELECT next_document_number('EMPLOYEE_ADVANCE'::varchar,
                                                    @branchId::uuid, @date::date,
                                                    'ADV'::varchar, 6::smallint)
                        """, new { branchId = line.BranchId, date }, tx,
                        cancellationToken: ct));
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO employee_advances
                        (id, branch_id, doc_no, doc_date, employee_id, treasury_id,
                         credit_account_id, charge_account_id, amount, status, notes,
                         created_by, requested_installments, post_immediately,
                         approved_by, approved_at, posted_at, posted_by)
                    VALUES (@id, @branchId, @advanceDocNo, @date, @employeeId, NULL,
                            @clearingId, @chargeAccount, @amount, 'posted', @notes,
                            @userId, 1, true, @userId, now(), now(), @userId)
                    """, new { id = createdAdvanceId, branchId = line.BranchId, advanceDocNo,
                        date, employeeId = line.EmployeeId, clearingId = clearing.Id,
                        chargeAccount = debitAccount, amount,
                        notes = description, userId }, tx, cancellationToken: ct));
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO employee_advance_installments
                        (id, advance_id, no, due_date, amount, paid_amount, status)
                    VALUES (@id, @advanceId, 1, @dueDate, @amount, 0, 'open')
                    """, new { id = Guid.CreateVersion7(), advanceId = createdAdvanceId,
                        dueDate = date.AddMonths(1), amount }, tx, cancellationToken: ct));
                createdAdvances.Add(createdAdvanceId.Value);
            }

            var journalId = await CreateJournalAsync(connection, tx, line.BranchId, date,
                docNo, description, lineId, userId, ct,
                new List<(Guid, decimal, decimal)>
                {
                    (debitAccount, amount, 0m), (clearing.Id, 0m, amount)
                });
            journalIds.Add(journalId);
            if (createdAdvanceId is { } advanceId)
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE employee_advances SET journal_entry_id = @journalId WHERE id = @advanceId",
                    new { journalId, advanceId }, tx, cancellationToken: ct));

            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO branch_distribution_lines
                    (id, distribution_id, line_no, branch_id, amount, charge_type,
                     account_id, employee_id, created_advance_id, journal_entry_id)
                VALUES (@lineId, @distributionId, @lineNo, @branchId, @amount, @chargeType,
                        @accountId, @employeeId, @createdAdvanceId, @journalId)
                """, new { lineId, distributionId, lineNo, branchId = line.BranchId, amount,
                    chargeType = line.ChargeType,
                    accountId = line.ChargeType == BranchDistributionChargeTypes.Account
                        ? line.AccountId : null,
                    employeeId = line.ChargeType == BranchDistributionChargeTypes.Payroll
                        ? line.EmployeeId : null,
                    createdAdvanceId, journalId }, tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
        return new BranchDistributionResult
        {
            Id = distributionId, DocNo = docNo, SourceType = input.SourceType,
            SourceId = input.SourceId, SourceBranchId = source.BranchId,
            TotalAmount = total,
            RemainingAmount = Math.Round(source.Available - total, 2),
            CreatedAdvanceIds = createdAdvances, JournalEntryIds = journalIds
        };
    }

    private static void ValidateLines(BranchDistributionInput input)
    {
        if (!BranchDistributionSources.All.Contains(input.SourceType)
            || input.SourceId == Guid.Empty || input.Lines.Count == 0)
            throw new ValidationAppException("validation.branch_distribution_lines");
        foreach (var line in input.Lines)
        {
            if (line.BranchId == Guid.Empty || line.Amount <= 0
                || !BranchDistributionChargeTypes.All.Contains(line.ChargeType)
                || (line.ChargeType == BranchDistributionChargeTypes.Account
                    && (line.AccountId is null || line.AccountId == Guid.Empty))
                || (line.ChargeType == BranchDistributionChargeTypes.Payroll
                    && (line.EmployeeId is null || line.EmployeeId == Guid.Empty)))
                throw new ValidationAppException("validation.branch_distribution_lines");
        }
    }

    private async Task<SourceInfo> LoadSourceAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string sourceType, Guid sourceId, bool lockRow,
        CancellationToken ct)
    {
        var already = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(total_amount), 0) FROM branch_distributions
            WHERE source_type = @sourceType AND source_id = @sourceId
            """, new { sourceType, sourceId }, tx, cancellationToken: ct));

        switch (sourceType)
        {
            case BranchDistributionSources.Advance:
            {
                var row = await connection.QuerySingleOrDefaultAsync<(
                    Guid BranchId, string? BranchName, string? DocNo, Guid EmployeeId,
                    Guid? ChargeAccountId, decimal Amount, decimal Paid, string Status)>(
                    new CommandDefinition($"""
                        SELECT a.branch_id AS BranchId, b.name_ar AS BranchName,
                               a.doc_no AS DocNo, a.employee_id AS EmployeeId,
                               a.charge_account_id AS ChargeAccountId, a.amount AS Amount,
                               COALESCE((SELECT SUM(s.amount)
                                         FROM employee_advance_settlements s
                                         WHERE s.advance_id = a.id), 0) AS Paid,
                               a.status AS Status
                        FROM employee_advances a
                        JOIN branches b ON b.id = a.branch_id
                        WHERE a.id = @sourceId {(lockRow ? "FOR UPDATE OF a" : "")}
                        """, new { sourceId }, tx, cancellationToken: ct));
                if (row.BranchId == Guid.Empty)
                    throw new ValidationAppException("validation.branch_distribution_source");
                if (row.Status == "draft")
                    throw new ValidationAppException("validation.branch_distribution_draft");
                if (row.Status != "posted" || row.ChargeAccountId is null)
                    throw new ValidationAppException("validation.branch_distribution_source");
                return new SourceInfo(row.BranchId, row.BranchName, row.DocNo, null,
                    Math.Max(0, row.Amount - row.Paid), already, row.EmployeeId,
                    new[] { (row.ChargeAccountId.Value, row.Amount) });
            }
            case BranchDistributionSources.Penalty:
            {
                var row = await connection.QuerySingleOrDefaultAsync<(
                    Guid BranchId, string? BranchName, string? DocNo, Guid AccountId,
                    decimal Debit, decimal Credit, decimal Settled, string EntryStatus,
                    Guid? EmployeeId, string? Description)>(new CommandDefinition($"""
                        SELECT je.branch_id AS BranchId, b.name_ar AS BranchName,
                               je.reference AS DocNo, l.account_id AS AccountId,
                               l.debit AS Debit, l.credit AS Credit,
                               COALESCE((SELECT SUM(s.amount)
                                         FROM employee_advance_settlements s
                                         WHERE s.source_line_id = l.id), 0) AS Settled,
                               je.status AS EntryStatus,
                               COALESCE(l.employee_id,
                                   (SELECT p.employee_id FROM employee_penalties p
                                    WHERE p.source_line_id = l.id LIMIT 1)) AS EmployeeId,
                               l.description AS Description
                        FROM journal_entry_lines l
                        JOIN journal_entries je ON je.id = l.entry_id
                        JOIN branches b ON b.id = je.branch_id
                        WHERE l.id = @sourceId {(lockRow ? "FOR UPDATE OF l" : "")}
                        """, new { sourceId }, tx, cancellationToken: ct));
                if (row.BranchId == Guid.Empty || row.EntryStatus != EntryStatuses.Posted
                    || row.Debit - row.Credit <= 0)
                    throw new ValidationAppException("validation.branch_distribution_source");
                return new SourceInfo(row.BranchId, row.BranchName, row.DocNo, row.Description,
                    Math.Max(0, row.Debit - row.Credit - row.Settled), already,
                    row.EmployeeId, new[] { (row.AccountId, row.Debit - row.Credit) });
            }
            case BranchDistributionSources.Expense:
            {
                var row = await connection.QuerySingleOrDefaultAsync<(
                    Guid BranchId, string? BranchName, string? DocNo, decimal Total,
                    string Status, Guid? TreasuryId, Guid? EmployeeAdvanceId,
                    decimal PaidLater)>(new CommandDefinition($"""
                        SELECT e.branch_id AS BranchId, b.name_ar AS BranchName,
                               e.doc_no AS DocNo, e.total_amount AS Total,
                               e.status AS Status, e.treasury_id AS TreasuryId,
                               e.employee_advance_id AS EmployeeAdvanceId,
                               COALESCE((SELECT SUM(p.amount)
                                         FROM operating_expense_payments p
                                         WHERE p.expense_id = e.id
                                           AND p.status = 'posted'), 0) AS PaidLater
                        FROM operating_expenses e
                        JOIN branches b ON b.id = e.branch_id
                        WHERE e.id = @sourceId {(lockRow ? "FOR UPDATE OF e" : "")}
                        """, new { sourceId }, tx, cancellationToken: ct));
                if (row.BranchId == Guid.Empty)
                    throw new ValidationAppException("validation.branch_distribution_source");
                if (row.Status == OperatingExpenseStatuses.Draft)
                    throw new ValidationAppException("validation.branch_distribution_draft");
                if (row.Status != OperatingExpenseStatuses.Posted)
                    throw new ValidationAppException("validation.branch_distribution_source");
                if (row.EmployeeAdvanceId is not null)
                    throw new ValidationAppException(
                        "validation.branch_distribution_linked_advance");

                var lines = (await connection.QueryAsync<(
                    Guid AccountId, decimal Amount, bool IsStock)>(new CommandDefinition("""
                        SELECT account_id AS AccountId, amount AS Amount,
                               (item_id IS NOT NULL) AS IsStock
                        FROM operating_expense_lines WHERE expense_id = @sourceId
                        """, new { sourceId }, tx, cancellationToken: ct))).ToList();
                var nonStock = lines.Where(l => !l.IsStock).ToList();
                if (nonStock.Count == 0 || nonStock.Sum(l => l.Amount) <= 0)
                    throw new ValidationAppException("validation.branch_distribution_stock");
                // سقف التوزيع: المدفوع فعليًا فقط، وبنسبة الجزء غير المخزني.
                var paid = row.TreasuryId is not null ? row.Total : row.PaidLater;
                var cap = row.Total > 0
                    ? Math.Round(paid * nonStock.Sum(l => l.Amount) / row.Total, 2,
                        MidpointRounding.AwayFromZero)
                    : 0;
                var basis = nonStock.GroupBy(l => l.AccountId)
                    .Select(g => (g.Key, g.Sum(l => l.Amount))).ToList();
                return new SourceInfo(row.BranchId, row.BranchName, row.DocNo, null,
                    Math.Max(0, cap - already), already, null, basis);
            }
            default:
                throw new ValidationAppException("validation.branch_distribution_source");
        }
    }

    /// <summary>توزيع دائن الأصل على حساباته بنسبها مع ضبط التقريب على آخر سطر.</summary>
    private static List<(Guid AccountId, decimal Amount)> AllocateCredits(
        IReadOnlyList<(Guid AccountId, decimal Basis)> basis, decimal total)
    {
        var basisTotal = basis.Sum(b => b.Basis);
        var result = new List<(Guid, decimal)>();
        var allocated = 0m;
        for (var i = 0; i < basis.Count; i++)
        {
            var amount = i == basis.Count - 1
                ? total - allocated
                : Math.Round(total * basis[i].Basis / basisTotal, 2,
                    MidpointRounding.AwayFromZero);
            allocated += amount;
            if (amount != 0) result.Add((basis[i].AccountId, amount));
        }
        return result;
    }

    private async Task<(Guid Id, string? Name)?> LoadClearingAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<(Guid? Id, string? Name)>(
            new CommandDefinition("""
                SELECT pd.account_id AS Id, a.name_ar AS Name
                FROM posting_defaults pd
                LEFT JOIN accounts a ON a.id = pd.account_id
                WHERE pd.setting_key = @key
                """, new { key = PostingKeys.InterBranchClearing }, tx,
                cancellationToken: ct));
        return row.Id is { } id && id != Guid.Empty ? (id, row.Name) : null;
    }

    private async Task<Guid?> LoadDefaultAccountAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string key, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT account_id FROM posting_defaults WHERE setting_key = @key
            """, new { key }, tx, cancellationToken: ct));

    /// <summary>حساب ورقي نشط، ليس أطرافًا ولا خزينة ولا مركز تكلفة إجباريًا.</summary>
    private async Task AssertAccountChargeableAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid accountId, CancellationToken ct)
    {
        var ok = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1 FROM accounts a
                WHERE a.id = @accountId AND a.is_active AND NOT a.is_group
                  AND a.account_type NOT IN ('asset_receivable', 'liability_payable')
                  AND a.cost_center_policy <> 2
                  AND NOT EXISTS (SELECT 1 FROM treasuries t
                                  WHERE t.account_id = a.id))
            """, new { accountId }, tx, cancellationToken: ct));
        if (!ok)
            throw new ValidationAppException("validation.branch_distribution_account");
    }

    private async Task AssertEmployeeEligibleAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid employeeId, Guid branchId, DateTime date,
        CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<(
            bool? IsActive, bool Linked, string? ProfileStatus, DateOnly? ServiceEnd)>(
            new CommandDefinition("""
                SELECT e.is_active AS IsActive,
                       (e.branch_id = @branchId
                        OR EXISTS (SELECT 1 FROM employee_branches eb
                                   WHERE eb.employee_id = e.id
                                     AND eb.branch_id = @branchId)
                        OR (e.branch_id IS NULL
                            AND NOT EXISTS (SELECT 1 FROM employee_branches eb
                                            WHERE eb.employee_id = e.id))) AS Linked,
                       p.status AS ProfileStatus,
                       p.service_end_date AS ServiceEnd
                FROM employees e
                LEFT JOIN payroll_employee_profiles p ON p.employee_id = e.id
                WHERE e.id = @employeeId
                """, new { employeeId, branchId }, tx, cancellationToken: ct));
        if (row.IsActive is null)
            throw new ValidationAppException("validation.branch_distribution_employee");
        if (!row.Linked)
            throw new ValidationAppException("validation.employee_branch_not_linked");
        if (row.IsActive == false
            || row.ProfileStatus is PayrollEmployeeStatuses.Suspended
                or PayrollEmployeeStatuses.Terminated
            || (row.ServiceEnd is { } end && end < DateOnly.FromDateTime(date)))
            throw new ValidationAppException("validation.branch_distribution_employee");
    }

    private async Task AssertPeriodOpenAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, DateTime date, Guid branchId, CancellationToken ct)
    {
        var closed = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT fn_period_is_closed(@date::date, @branchId, 'ACCOUNTING')",
            new { date, branchId }, tx, cancellationToken: ct));
        if (closed)
            throw new ValidationAppException("validation.period_closed");
    }

    /// <summary>قيد عام مرحّل فوراً (بلا بوابة شفت) بفرع واحد.</summary>
    private async Task<Guid> CreateJournalAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, DateTime date, string? docNo,
        string description, Guid sourceId, Guid userId, CancellationToken ct,
        IReadOnlyList<(Guid AccountId, decimal Debit, decimal Credit)> lines)
    {
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'general' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var entryId = Guid.CreateVersion7();
        var total = lines.Sum(l => l.Debit);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    'branch_distribution', @sourceId, @total, @total, @userId)
            """, new { entryId, journalId, branchId, date, docNo, description, sourceId,
                total, userId }, tx, cancellationToken: ct));
        var lineNo = 0;
        foreach (var line in lines)
        {
            lineNo++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entry_lines
                    (id, entry_id, line_no, account_id, description, debit, credit,
                     branch_id, entry_date)
                VALUES (@id, @entryId, @lineNo, @accountId, @description, @debit, @credit,
                        @branchId, @date)
                """, new { id = Guid.CreateVersion7(), entryId, lineNo,
                    accountId = line.AccountId, description, debit = line.Debit,
                    credit = line.Credit, branchId, date }, tx, cancellationToken: ct));
        }
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        return entryId;
    }
}
