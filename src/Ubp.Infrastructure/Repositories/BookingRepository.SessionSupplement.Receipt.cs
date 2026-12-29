using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// إيصال سداد ملحق الجلسة — 0374: سند قبض مسودة على شفت السداد الحالي
/// يزيد متوقع الخزينة فورًا ويُرحَّل مع اعتماد مراجعة شفته (كتحصيل مسودة
/// نقطة البيع)، ومخصص على الحجز فيقفل استحقاق الملحق. بلا أي شفت يُرحَّل
/// فورًا كالتحصيل العادي. عمولتا العميل والمزود كما في التحصيل العادي.
/// </summary>
public sealed partial class BookingRepository
{
    private async Task<(Guid Id, string No, string Status)> CreateSupplementReceiptAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid supplementId,
        SupplementOriginal original, Guid treasuryId, decimal amount, string reason,
        Guid userId, CancellationToken ct)
    {
        var treasury = await connection.QuerySingleOrDefaultAsync<(
            Guid MethodId, Guid AccountId, string TreasuryType, Guid? ClearingAccountId,
            decimal FeePercent, decimal ProviderFeePercent, decimal ProviderFeeFixed)>(
            new CommandDefinition("""
            SELECT m.id AS MethodId, t.account_id AS AccountId,
                   t.treasury_type AS TreasuryType, m.clearing_account_id AS ClearingAccountId,
                   t.collection_fee_percent AS FeePercent,
                   t.provider_fee_percent AS ProviderFeePercent,
                   t.provider_fee_amount AS ProviderFeeFixed
            FROM treasuries t
            LEFT JOIN LATERAL (
                SELECT mm.id, mm.clearing_account_id
                FROM treasury_methods mm
                WHERE mm.treasury_id = t.id AND mm.is_active
                ORDER BY (mm.code = 'DEFAULT') DESC, mm.code
                LIMIT 1
            ) m ON true
            WHERE t.id = @treasuryId AND t.is_active
              AND (t.is_company_wide OR t.branch_id = @branchId
                   OR EXISTS (SELECT 1 FROM treasury_branches tb
                              WHERE tb.treasury_id = t.id AND tb.branch_id = @branchId))
            """, new { treasuryId, branchId = original.BranchId }, tx, cancellationToken: ct));
        if (treasury.MethodId == Guid.Empty || treasury.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.treasury_method_not_found");

        var fee = treasury.FeePercent <= 0 ? 0m : Math.Round(
            amount * treasury.FeePercent / (100m + treasury.FeePercent), 2,
            MidpointRounding.AwayFromZero);
        var providerFee = Math.Round(amount * treasury.ProviderFeePercent / 100m +
            treasury.ProviderFeeFixed, 2, MidpointRounding.AwayFromZero);
        if (fee < 0 || fee >= amount || providerFee < 0 || providerFee >= amount)
            throw new ValidationAppException("validation.invalid_fee");
        var collected = amount - fee;

        var shiftId = await ShiftPostingGate.DeferralShiftIdAsync(connection, tx,
            original.BranchId, ct, includeAwaitingReview: true);
        var docDate = DateTime.UtcNow.Date;
        var no = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('RCV'::varchar, @branchId::uuid, @docDate::date,
                                        'RCV'::varchar, 6::smallint)
            """, new { branchId = original.BranchId, docDate }, tx, cancellationToken: ct))!;
        var voucherId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO vouchers (id, branch_id, doc_date, doc_no, status, voucher_type,
                party_type, party_id, party_name, treasury_id, total_amount, fee_total,
                provider_fee_total, shift_id, notes, created_by)
            VALUES (@id, @branchId, @docDate, @no, 'draft', 'receipt', 'C', @customerId,
                    (SELECT name_ar FROM customers WHERE id = @customerId), @treasuryId,
                    @amount, @fee, @providerFee, @shiftId, @notes, @userId)
            """, new { id = voucherId, branchId = original.BranchId, docDate, no,
                customerId = original.CustomerId, treasuryId, amount, fee, providerFee,
                shiftId, notes = "سداد ملحق جلسة — " + reason, userId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO voucher_lines (voucher_id, line_no, treasury_method_id, amount,
                fee_amount, reference)
            VALUES (@id, 1, @methodId, @amount, @fee, NULL)
            """, new { id = voucherId, methodId = treasury.MethodId, amount, fee }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO booking_payments (booking_id, voucher_id, amount, created_by, notes)
            VALUES (@bookingId, @voucherId, @collected, @userId, @notes)
            """, new { bookingId = original.BookingId, voucherId, collected, userId,
                notes = "سداد ملحق جلسة" }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE booking_session_supplements SET voucher_id = @voucherId WHERE id = @id",
            new { voucherId, id = supplementId }, tx, cancellationToken: ct));

        if (shiftId is not null)
            return (voucherId, no, VoucherStatuses.Draft);

        // بلا شفت: قيد مرحّل فورًا (خزينة/مقاصة مدين، دفعات عملاء دائن بالصافي).
        var advances = await ResolveAccountAsync(connection, tx,
            PostingKeys.CustomerAdvances, ct);
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = @type AND is_active " +
            "ORDER BY sort_order LIMIT 1",
            new { type = treasury.TreasuryType == TreasuryTypes.Cash ? "cash" : "bank" },
            tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var entryId = Guid.CreateVersion7();
        var description = $"سداد ملحق جلسة {no}";
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @docDate, @no, @description, 'draft',
                    'voucher', @voucherId, @collected, @collected, @userId)
            """, new { entryId, journalId, branchId = original.BranchId, docDate, no,
                description, voucherId, collected, userId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, customer_id,
                 branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @debit, @description, @collected, 0, NULL,
                    @branchId, @docDate),
                   (@id2, @entryId, 2, @credit, @description, 0, @collected, @customerId,
                    @branchId, @docDate)
            """, new { id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
                debit = treasury.ClearingAccountId ?? treasury.AccountId, credit = advances,
                description, collected, branchId = original.BranchId, docDate,
                customerId = original.CustomerId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE vouchers SET status = 'posted', posted_at = now(), posted_by = @userId,
                journal_entry_id = @entryId WHERE id = @id
            """, new { userId, entryId, id = voucherId }, tx, cancellationToken: ct));
        return (voucherId, no, VoucherStatuses.Posted);
    }
}
