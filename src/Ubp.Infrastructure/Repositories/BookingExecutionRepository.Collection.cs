using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class BookingExecutionRepository
{
    /// <summary>
    /// تحصيل مع تنفيذ جلسة فائتة في نفس المعاملة: سند قبض بتاريخ يوم
    /// الشفت مربوط به صراحةً وقيده مسودة ترحّل مع اعتماد مراجعته،
    /// مخصَّص على الحجز بصافي المحصل بعد عمولة العميل، وبحد المتبقي
    /// المستحق بمعادلته الموحدة كما في تحصيل الخدمات المحجوزة.
    /// </summary>
    private static async Task<(Guid VoucherId, string VoucherNo)> CollectWithExecutionAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, BookingExecutionInput input,
        Guid branchId, Guid bookingId, Guid customerId, DateTime executionDate,
        Guid missedShiftId, Guid userId, CancellationToken ct)
    {
        var amount = Math.Round(input.CollectionAmount, 2, MidpointRounding.AwayFromZero);

        var remaining = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT GREATEST(b.total_amount
                   + COALESCE((SELECT SUM(amount) FROM booking_session_supplements
                               WHERE booking_id = b.id AND status = 'active'), 0)
                   + b.opening_executed_due_amount
                   - b.deposit_amount
                   - (COALESCE((SELECT SUM(bp.amount) FROM booking_payments bp
                                WHERE bp.booking_id = b.id), 0)
                      + COALESCE((SELECT SUM(paid_amount)
                                  FROM service_transfer_paid_allocations
                                  WHERE target_booking_id = b.id AND status = 'active'), 0)
                      - COALESCE((SELECT SUM(paid_amount)
                                  FROM service_transfer_paid_allocations
                                  WHERE source_booking_id = b.id AND status = 'active'), 0))
                   - b.settled_amount
                   + COALESCE((SELECT SUM(refund_amount + revenue_adjustment)
                               FROM customer_account_settlement_lines
                               WHERE booking_id = b.id), 0)
                   - COALESCE((SELECT SUM(total_amount) FROM booking_lines
                               WHERE booking_id = b.id
                                 AND operation_type = 'treatment'), 0)
                   - COALESCE((SELECT SUM(transfer_value)
                               FROM service_transfer_paid_allocations
                               WHERE source_booking_id = b.id AND status = 'active'), 0),
                   0)
            FROM bookings b WHERE b.id = @bookingId
            """, new { bookingId }, tx, cancellationToken: ct));
        if (amount > remaining)
            throw new ValidationAppException("validation.collection_exceeds_remaining",
                new Dictionary<string, string> { ["amount"] = remaining.ToString("N2") });

        var treasury = await connection.QuerySingleOrDefaultAsync<(Guid MethodId,
            Guid AccountId, string TreasuryType, Guid? ClearingAccountId,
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
                  AND (@methodId::uuid IS NULL OR mm.id = @methodId::uuid)
                ORDER BY (mm.code = 'DEFAULT') DESC, mm.code
                LIMIT 1
            ) m ON true
            WHERE t.id = @treasuryId AND (t.is_company_wide OR t.branch_id = @branchId
                  OR EXISTS (SELECT 1 FROM treasury_branches tb
                             WHERE tb.treasury_id = t.id AND tb.branch_id = @branchId))
              AND t.is_active
            """, new
            {
                methodId = input.CollectionMethodId == Guid.Empty
                    ? (Guid?)null : input.CollectionMethodId,
                treasuryId = input.CollectionTreasuryId, branchId
            }, tx, cancellationToken: ct));
        if (treasury.MethodId == Guid.Empty || treasury.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.treasury_method_not_found");

        var fee = treasury.FeePercent <= 0 ? 0m : Math.Round(
            amount * treasury.FeePercent / (100m + treasury.FeePercent), 2,
            MidpointRounding.AwayFromZero);
        var providerFee = Math.Round(amount * treasury.ProviderFeePercent / 100m +
            treasury.ProviderFeeFixed, 2, MidpointRounding.AwayFromZero);
        if (fee < 0 || fee >= amount || providerFee < 0 || providerFee >= amount)
            throw new ValidationAppException("validation.invalid_fee");
        var net = amount - fee;

        var voucherNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('RCV'::varchar, @branchId::uuid, @docDate::date,
                                        'RCV'::varchar, 6::smallint)
            """, new { branchId, docDate = executionDate }, tx, cancellationToken: ct))!;
        var voucherId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO vouchers (id, branch_id, doc_date, doc_no, status, voucher_type,
                party_type, party_id, party_name, treasury_id, total_amount, fee_total,
                provider_fee_total, shift_id, notes, created_by)
            VALUES (@voucherId, @branchId, @docDate, @voucherNo, 'draft', 'receipt', 'C',
                    @customerId, (SELECT name_ar FROM customers WHERE id = @customerId),
                    @treasuryId, @amount, @fee, @providerFee, @missedShiftId,
                    'تحصيل مع تنفيذ جلسة فائتة', @userId)
            """, new
        {
            voucherId, branchId, docDate = executionDate, voucherNo, customerId,
            treasuryId = input.CollectionTreasuryId, amount, fee, providerFee,
            missedShiftId, userId
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO voucher_lines (voucher_id, line_no, treasury_method_id, amount,
                fee_amount, reference)
            VALUES (@voucherId, 1, @methodId, @amount, @fee, NULL)
            """, new { voucherId, methodId = treasury.MethodId, amount, fee }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO booking_payments (booking_id, voucher_id, amount, created_by, notes)
            VALUES (@bookingId, @voucherId, @net, @userId, 'تحصيل مع تنفيذ جلسة فائتة')
            """, new { bookingId, voucherId, net, userId }, tx, cancellationToken: ct));

        // قيد التحصيل مسودة مربوطة بالشفت المستهدف ترحّل مع اعتماد مراجعته.
        var journalType = treasury.TreasuryType == TreasuryTypes.Cash ? "cash" : "bank";
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = @journalType AND is_active " +
            "ORDER BY sort_order LIMIT 1", new { journalType }, tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var entryId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries (id, journal_id, branch_id, entry_date, reference,
                description, status, source_type, source_id, total_debit, total_credit,
                created_by, shift_id)
            VALUES (@entryId, @journalId, @branchId, @docDate, @voucherNo,
                    @description, 'draft', 'voucher', @voucherId, @net, @net,
                    @userId, @missedShiftId)
            """, new
        {
            entryId, journalId, branchId, docDate = executionDate, voucherNo,
            description = $"تحصيل مع تنفيذ جلسة فائتة {voucherNo}",
            voucherId, net, userId, missedShiftId
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, description,
                debit, credit, customer_id, branch_id, entry_date)
            VALUES (@lineId, @entryId, 1, @accountId, @description, @net, 0,
                    NULL, @branchId, @docDate),
                   (@lineId2, @entryId, 2, @advancesId, @description, 0, @net,
                    @customerId, @branchId, @docDate)
            """, new
        {
            lineId = Guid.CreateVersion7(), lineId2 = Guid.CreateVersion7(), entryId,
            accountId = treasury.ClearingAccountId ?? treasury.AccountId,
            advancesId = await NeedAccountAsync(connection, tx,
                PostingKeys.CustomerAdvances, ct),
            description = $"تحصيل مع تنفيذ جلسة فائتة {voucherNo}",
            net, customerId, branchId, docDate = executionDate
        }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE vouchers SET status = 'posted', posted_at = now(),
                posted_by = @userId, journal_entry_id = @entryId
            WHERE id = @voucherId
            """, new { userId, entryId, voucherId }, tx, cancellationToken: ct));

        return (voucherId, voucherNo);
    }
}
