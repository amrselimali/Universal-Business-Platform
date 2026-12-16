using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>مستودع دورات المرتبات — جزء قيود وروابط الترحيل. الصنف partial: كل جزء مسؤولية واحدة.</summary>
public sealed partial class PayrollRunRepository
{
    public async Task<PayrollJournalLink?> GetJournalLinkAsync(Guid payrollRunId, Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollJournalLink>(new CommandDefinition("""
            SELECT id AS Id, payroll_run_id AS PayrollRunId, journal_entry_id AS JournalEntryId,
                posting_type AS PostingType, status AS Status
            FROM payroll_journal_links WHERE payroll_run_id = @payrollRunId AND posting_type = @postingType
              AND status = 'posted'
            """, new { payrollRunId, employeeId, postingType = $"accrual:{employeeId:N}" }, cancellationToken: ct));
    }

    public async Task<PayrollJournalLink?> GetReversedJournalLinkAsync(Guid payrollRunId, Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollJournalLink>(new CommandDefinition("""
            SELECT id AS Id, payroll_run_id AS PayrollRunId, journal_entry_id AS JournalEntryId,
                posting_type AS PostingType, status AS Status
            FROM payroll_journal_links WHERE payroll_run_id = @payrollRunId AND posting_type = @postingType
              AND status = 'reversed'
            """, new { payrollRunId, employeeId, postingType = $"accrual:{employeeId:N}" }, cancellationToken: ct));
    }

    public Task SaveJournalLinkAsync(Guid payrollRunId, Guid employeeId, Guid journalEntryId,
        string postingType, CancellationToken ct = default) =>
        SaveJournalLinkAsync(null, null, payrollRunId, employeeId, journalEntryId,
            postingType, ct);

    public async Task SaveJournalLinkAsync(NpgsqlConnection? connection, NpgsqlTransaction? tx,
        Guid payrollRunId, Guid employeeId, Guid journalEntryId, string postingType,
        CancellationToken ct = default)
    {
        var ownsConnection = connection is null;
        connection ??= await _factory.OpenAsync(ct);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_journal_links (id, payroll_run_id, journal_entry_id, posting_type, status)
                VALUES (@Id, @PayrollRunId, @JournalEntryId, @PostingType, 'posted')
                ON CONFLICT (payroll_run_id, posting_type) WHERE branch_id IS NULL
                    DO UPDATE SET journal_entry_id = EXCLUDED.journal_entry_id, status = 'posted'
                """, new { Id = Guid.NewGuid(), PayrollRunId = payrollRunId, JournalEntryId = journalEntryId,
                    PostingType = $"{postingType}:{employeeId:N}" }, tx, cancellationToken: ct));
        }
        finally
        {
            if (ownsConnection) await connection.DisposeAsync();
        }
    }

    public async Task<PayrollJournalLink?> GetRunJournalLinkAsync(Guid payrollRunId,
        string postingType, Guid branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollJournalLink>(new CommandDefinition("""
            SELECT id AS Id, payroll_run_id AS PayrollRunId, journal_entry_id AS JournalEntryId,
                posting_type AS PostingType, status AS Status
            FROM payroll_journal_links
            WHERE payroll_run_id = @payrollRunId AND posting_type = @postingType
              AND branch_id = @branchId AND status = 'posted'
            """, new { payrollRunId, postingType, branchId }, cancellationToken: ct));
    }

    public async Task<PayrollJournalLink?> GetReversedRunJournalLinkAsync(Guid payrollRunId,
        string postingType, Guid branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollJournalLink>(new CommandDefinition("""
            SELECT id AS Id, payroll_run_id AS PayrollRunId, journal_entry_id AS JournalEntryId,
                posting_type AS PostingType, status AS Status
            FROM payroll_journal_links
            WHERE payroll_run_id = @payrollRunId AND posting_type = @postingType
              AND branch_id = @branchId AND status = 'reversed'
            """, new { payrollRunId, postingType, branchId }, cancellationToken: ct));
    }

    public async Task SaveRunJournalLinkAsync(NpgsqlConnection? connection, NpgsqlTransaction? tx,
        Guid payrollRunId, Guid branchId, Guid journalEntryId, string postingType,
        CancellationToken ct = default)
    {
        var ownsConnection = connection is null;
        connection ??= await _factory.OpenAsync(ct);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_journal_links
                    (id, payroll_run_id, branch_id, journal_entry_id, posting_type, status)
                VALUES (@Id, @PayrollRunId, @BranchId, @JournalEntryId, @PostingType, 'posted')
                ON CONFLICT (payroll_run_id, posting_type, branch_id) DO UPDATE
                    SET journal_entry_id = EXCLUDED.journal_entry_id, status = 'posted'
                """, new { Id = Guid.NewGuid(), PayrollRunId = payrollRunId, BranchId = branchId,
                    JournalEntryId = journalEntryId, PostingType = postingType }, tx,
                cancellationToken: ct));
        }
        finally
        {
            if (ownsConnection) await connection.DisposeAsync();
        }
    }

    /// <summary>اسم الفرع لعرضه في رسالة التحقق (فرع مقفول الفترة) — 0309.</summary>
    public async Task<string?> GetBranchNameAsync(Guid branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT name_ar FROM branches WHERE id = @branchId",
            new { branchId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollJournalLinkEntry>> ListJournalLinksAsync(
        Guid payrollRunId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await ListJournalLinksAsync(connection, null, payrollRunId, ct);
    }

    public async Task<IReadOnlyList<PayrollJournalLinkEntry>> ListJournalLinksAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid payrollRunId,
        CancellationToken ct = default)
    {
        var rows = await connection.QueryAsync<PayrollJournalLinkEntry>(new CommandDefinition("""
            SELECT l.id AS LinkId, l.journal_entry_id AS JournalEntryId,
                   je.branch_id AS BranchId, l.posting_type AS PostingType,
                   je.status AS EntryStatus, je.is_reversed AS IsReversed
            FROM payroll_journal_links l
            JOIN journal_entries je ON je.id = l.journal_entry_id
            WHERE l.payroll_run_id = @payrollRunId
              -- 'accrual' = قيد الدورة المجمّع (0309)، و'accrual:{employee}' للدورات القديمة
              AND (l.posting_type = 'accrual' OR l.posting_type LIKE 'accrual:%')
              AND l.status = 'posted'
            ORDER BY l.posting_type
            """, new { payrollRunId }, tx, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task MarkJournalLinkReversedAsync(Guid linkId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await MarkJournalLinkReversedAsync(connection, tx, linkId, ct);
        await tx.CommitAsync(ct);
    }

    public async Task MarkJournalLinkReversedAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid linkId, CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_journal_links SET status = 'reversed'
            WHERE id = @linkId AND status = 'posted'
            """, new { linkId }, tx, cancellationToken: ct));

    public async Task AssertPeriodOpenAsync(DateOnly date, Guid branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        try
        {
            // نفس نمط ترحيل السندات (TreasuryRepository.Post.cs): الوحدة 'ACCOUNTING'
            // تطابق مشغّل القيود، فيتسق الفحص المسبق مع الفرض النهائي.
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_assert_period_open(@date::date, @branchId, 'ACCOUNTING')",
                new { date, branchId }, cancellationToken: ct));
        }
        catch (PostgresException ex) when (ex.MessageText.StartsWith("PERIOD_CLOSED", StringComparison.Ordinal))
        {
            var period = ex.MessageText.Split(':', 2).ElementAtOrDefault(1)?.Trim() ?? "";
            throw new ValidationAppException("validation.payroll_period_closed",
                new Dictionary<string, string> { ["period"] = period });
        }
    }
}
