using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من TreasuryRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class TreasuryRepository
{
    /// <summary>قيد مسودة + بنود + ترحيل ذري عبر fn_gl_post_entry.</summary>
    private static async Task CreateVoucherEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid entryId, string treasuryType, Guid branchId, DateTime docDate,
        string docNo, string description, IReadOnlyList<JournalLine> gl, Guid userId,
        Guid? sourceId, CancellationToken ct, string sourceType = "voucher",
        string? journalTypeOverride = null, Guid? deferToShift = null, bool postImmediately = false)
    {
        var debit = gl.Sum(x => x.Debit);
        var credit = gl.Sum(x => x.Credit);
        if (Math.Round(debit - credit, 2, MidpointRounding.AwayFromZero) != 0)
            throw new ValidationAppException("validation.entry_not_balanced");

        var journalType = journalTypeOverride ??
                          (treasuryType == TreasuryTypes.Cash ? "cash" : "bank");
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = @journalType AND is_active " +
            "ORDER BY sort_order LIMIT 1", new { journalType }, tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries (id, journal_id, branch_id, entry_date, reference,
                description, status, source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @docDate, @docNo, @description, 'draft',
                    @sourceType, @sourceId, @debit, @credit, @userId)
            """, new
        {
            entryId, journalId, branchId, docDate, docNo, description, sourceType, sourceId,
            debit, credit, userId
        }, tx, cancellationToken: ct));

        var lineNo = 0;
        foreach (var line in gl)
        {
            lineNo++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, description,
                    debit, credit, customer_id, supplier_id, branch_id, entry_date)
                VALUES (@lineId, @entryId, @lineNo, @accountId, @description, @debit, @credit,
                        @customerId, @supplierId, @branchId, @docDate)
                """, new
            {
                lineId = Guid.CreateVersion7(), entryId, lineNo, accountId = line.AccountId,
                description, debit = line.Debit, credit = line.Credit,
                customerId = line.CustomerId, supplierId = line.SupplierId, branchId, docDate
            }, tx, cancellationToken: ct));
        }

        // شفت محدد صراحةً (مغلق تحت المراجعة) ⇒ ربط القيد به؛ ويُرحَّل فورًا عند طلب ذلك
        // (قيود اعتماد المراجعة نفسها لا تُؤجَّل إلى شفت أحدث) — 0221.
        if (deferToShift is { } forcedShift)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE journal_entries SET shift_id = @forcedShift WHERE id = @entryId",
                new { forcedShift, entryId }, tx, cancellationToken: ct));
            if (!postImmediately) return;
        }
        // أثناء شفت مفتوح: يبقى القيد مسودة مرتبطة بالشفت ويُعتمد عند اعتماد المراجعة — 0220.
        else if (!postImmediately &&
                 await ShiftPostingGate.TryDeferAsync(connection, tx, branchId, entryId, ct))
            return;

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
    }

    /// <summary>
    /// قيد التسوية عند تخصيص دفعة على فاتورة (D5/N12):
    /// قبض: Dr دفعات العملاء / Cr ذمم العملاء، وصرف: Dr ذمم الموردين / Cr دفعات الموردين.
    /// </summary>
    private static async Task CreateSettlementEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Voucher voucher, AllocationTarget target, decimal amount,
        Guid userId, CancellationToken ct)
    {
        var defaults = (await connection.QueryAsync<(string Key, Guid? AccountId)>(
            new CommandDefinition("SELECT setting_key, account_id FROM posting_defaults",
                transaction: tx, cancellationToken: ct)))
            .Where(r => r.AccountId.HasValue)
            .ToDictionary(r => r.Key, r => r.AccountId!.Value, StringComparer.OrdinalIgnoreCase);

        Guid Need(string key) => defaults.TryGetValue(key, out var account) ? account
            : throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string> { ["key"] = key, ["module"] = "treasury" });

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_assert_period_open(@docDate::date, @branchId, 'ACCOUNTING')",
            new { docDate = DateTime.Today, branchId = voucher.BranchId }, tx,
            cancellationToken: ct));

        var isReceipt = voucher.VoucherType == VoucherTypes.Receipt;
        var customerId = isReceipt ? voucher.PartyId : null;
        var supplierId = isReceipt ? null : voucher.PartyId;
        var gl = isReceipt
            ? new List<JournalLine>
            {
                new(Need(PostingKeys.CustomerAdvances), amount, 0, customerId),
                new(Need(PostingKeys.CustomerReceivable), 0, amount, customerId)
            }
            : new List<JournalLine>
            {
                new(Need(PostingKeys.SupplierPayable), amount, 0, null, supplierId),
                new(Need(PostingKeys.SupplierAdvances), 0, amount, null, supplierId)
            };

        await CreateVoucherEntryAsync(connection, tx, Guid.CreateVersion7(), TreasuryTypes.Cash,
            voucher.BranchId, DateTime.Today, voucher.DocNo ?? "",
            $"تخصيص {voucher.DocNo} على {target.DocNo}", gl, userId, null, ct, "voucher",
            "general");
    }

}
