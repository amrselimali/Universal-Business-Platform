using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class BookingCollectionRepository
{
    private sealed record PayRow(Guid TreasuryId, Guid MethodId, decimal Amount, decimal Fee,
        decimal ProviderFee, decimal Collected, Guid AccountId, string TreasuryType,
        Guid? ClearingAccountId, Guid? FeeAccountId);

    public async Task<BookingCollectionResult> CollectAsync(Guid voucherId,
        BookingCollectionInput input, Guid userId, CancellationToken ct = default)
    {
        if (input.BranchId == Guid.Empty || input.CustomerId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");

        var lines = input.Lines.Where(l => l.Amount > 0).ToList();
        if (lines.Count == 0)
            throw new ValidationAppException("validation.document_has_no_lines");
        if (lines.Select(l => l.BookingId).Distinct().Count() != lines.Count)
            throw new ValidationAppException("validation.booking_duplicate_line");

        var bookingTotal = Math.Round(lines.Sum(l => l.Amount), 2, MidpointRounding.AwayFromZero);
        if (bookingTotal <= 0) throw new ValidationAppException("validation.voucher_amount");

        var payments = input.Payments.Where(p => p.Amount > 0).ToList();
        if (payments.Count == 0 && input.TreasuryId != Guid.Empty)
            payments.Add(new PosPaymentInput
            {
                TreasuryId = input.TreasuryId, TreasuryMethodId = input.TreasuryMethodId,
                Amount = bookingTotal
            });
        // الاستخدام وحده طريقة سداد كاملة بلا خزينة/سند جديد — 0360.
        if (payments.Count == 0 && input.UnallocatedAdvanceUseAmount <= 0)
            throw new ValidationAppException("validation.required_fields");
        if (payments.Select(p => p.TreasuryId).Distinct().Count() != payments.Count)
            throw new ValidationAppException("validation.payment_duplicate_method");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // الخزائن هي طرق الدفع: تُستخدم طريقة الخزينة الافتراضية وعمولة مزود الخدمة — 0093.
        var payRows = new List<PayRow>();
        foreach (var payment in payments)
        {
            var m = await connection.QuerySingleOrDefaultAsync<(Guid TreasuryId, Guid MethodId,
                Guid AccountId, string TreasuryType, Guid? ClearingAccountId, Guid? FeeAccountId,
                decimal FeePercent, decimal ProviderFeePercent, decimal ProviderFeeFixed)>(
                new CommandDefinition("""
                SELECT t.id AS TreasuryId, m.id AS MethodId, t.account_id AS AccountId,
                       t.treasury_type AS TreasuryType, m.clearing_account_id AS ClearingAccountId,
                       t.collection_fee_account_id AS FeeAccountId,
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
                    methodId = payment.TreasuryMethodId == Guid.Empty
                        ? (Guid?)null
                        : payment.TreasuryMethodId,
                    treasuryId = payment.TreasuryId, branchId = input.BranchId
                }, tx, cancellationToken: ct));
            if (m.MethodId == Guid.Empty || m.AccountId == Guid.Empty)
                throw new ValidationAppException("validation.treasury_method_not_found");

            var fee = m.FeePercent <= 0 ? 0m : Math.Round(
                payment.Amount * m.FeePercent / (100m + m.FeePercent), 2,
                MidpointRounding.AwayFromZero);
            var serviceBase = payment.Amount;
            var providerFee = Math.Round(serviceBase * m.ProviderFeePercent / 100m +
                m.ProviderFeeFixed, 2, MidpointRounding.AwayFromZero);
            if (fee < 0 || fee >= payment.Amount)
                throw new ValidationAppException("validation.invalid_fee");
            if (providerFee < 0 || providerFee >= payment.Amount)
                throw new ValidationAppException("validation.invalid_fee");
            payRows.Add(new PayRow(m.TreasuryId, m.MethodId, payment.Amount, fee, providerFee,
                payment.Amount - fee, m.AccountId, m.TreasuryType, m.ClearingAccountId,
                m.FeeAccountId));
        }

        var feeTotal = Math.Round(payRows.Sum(r => r.Fee), 2, MidpointRounding.AwayFromZero);
        var collectedTotal = Math.Round(payRows.Sum(r => r.Collected), 2,
            MidpointRounding.AwayFromZero);
        var advanceTotal = Math.Round(input.UnallocatedAdvanceAmount, 2,
            MidpointRounding.AwayFromZero);
        var useTotal = Math.Round(input.UnallocatedAdvanceUseAmount, 2,
            MidpointRounding.AwayFromZero);
        if (advanceTotal < 0 || advanceTotal > collectedTotal || useTotal < 0)
            throw new ValidationAppException("validation.unallocated_advance_amount");
        if (collectedTotal - advanceTotal + useTotal > bookingTotal)
            throw new ValidationAppException("validation.collection_exceeds_selected");

        var ids = lines.Select(l => l.BookingId).ToArray();
        var bookings = (await connection.QueryAsync<LockedBooking>(new CommandDefinition("""
            SELECT b.id AS Id, b.total_amount AS TotalAmount, b.deposit_amount AS DepositAmount,
                   b.opening_executed_due_amount AS ExecutedDueAmount,
                   b.settled_amount AS SettledAmount,
                   COALESCE((SELECT SUM(refund_amount + revenue_adjustment)
                             FROM customer_account_settlement_lines
                             WHERE booking_id = b.id), 0) AS SettlementAdjustmentAmount,
                   COALESCE((SELECT SUM(amount) FROM booking_session_supplements
                             WHERE booking_id = b.id AND status = 'active'), 0)
                       AS SupplementAmount,
                   COALESCE((SELECT SUM(bp.amount) FROM booking_payments bp
                             WHERE bp.booking_id = b.id), 0)
                   + COALESCE((SELECT SUM(paid_amount)
                               FROM service_transfer_paid_allocations
                               WHERE target_booking_id = b.id AND status = 'active'), 0)
                   - COALESCE((SELECT SUM(paid_amount)
                               FROM service_transfer_paid_allocations
                               WHERE source_booking_id = b.id AND status = 'active'), 0)
                       AS PaidAmount,
                   COALESCE((SELECT SUM(transfer_value)
                             FROM service_transfer_paid_allocations
                             WHERE source_booking_id = b.id AND status = 'active'), 0)
                       AS TransferOutValue,
                   -- العلاجي محمَّل على الموظف المسؤول فلا يُحصَّل من العميلة — 0367.
                   COALESCE((SELECT SUM(total_amount)
                             FROM booking_lines
                             WHERE booking_id = b.id
                               AND operation_type = 'treatment'), 0)
                       AS TreatmentAmount
            FROM bookings b
            WHERE b.id = ANY(@ids) AND b.customer_id = @customerId
              AND b.branch_id = @branchId
              AND b.status IN ('confirmed', 'partially_delivered', 'completed')
              AND b.source <> 'appointment'
            FOR UPDATE
            """, new { ids, customerId = input.CustomerId, branchId = input.BranchId }, tx,
            cancellationToken: ct))).ToDictionary(b => b.Id);
        if (bookings.Count != ids.Length)
            throw new ValidationAppException("validation.booking_not_found");

        foreach (var line in lines)
        {
            var booking = bookings[line.BookingId];
            // معادلة المتبقي الموحدة — 0315 (PaidAmount هنا صافي شامل التحويلات).
            var remaining = Math.Max(booking.TotalAmount + booking.SupplementAmount
                                     + booking.ExecutedDueAmount
                                     - booking.DepositAmount -
                                     booking.PaidAmount - booking.SettledAmount
                                     + booking.SettlementAdjustmentAmount -
                                     booking.TreatmentAmount -
                                     booking.TransferOutValue, 0);
            if (line.Amount > remaining)
                throw new ValidationAppException("validation.collection_exceeds_remaining",
                    new Dictionary<string, string> { ["amount"] = remaining.ToString("N2") });
        }

        var docDate = input.DocDate.Date;
        var vouchers = new List<(Guid Id, string No, decimal Collected)>();
        foreach (var group in payRows.GroupBy(r => r.TreasuryId))
        {
            var rows = group.ToList();
            var groupGross = Math.Round(rows.Sum(r => r.Amount), 2, MidpointRounding.AwayFromZero);
            var groupFee = Math.Round(rows.Sum(r => r.Fee), 2, MidpointRounding.AwayFromZero);
            var groupProviderFee = Math.Round(rows.Sum(r => r.ProviderFee), 2,
                MidpointRounding.AwayFromZero);
            var groupCollected = Math.Round(rows.Sum(r => r.Collected), 2,
                MidpointRounding.AwayFromZero);

            var no = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
                SELECT next_document_number('RCV'::varchar, @branchId::uuid, @docDate::date,
                                            'RCV'::varchar, 6::smallint)
                """, new { branchId = input.BranchId, docDate }, tx, cancellationToken: ct))!;

            var id = Guid.CreateVersion7();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO vouchers (id, branch_id, doc_date, doc_no, status, voucher_type,
                    party_type, party_id, party_name, treasury_id, total_amount, fee_total,
                    provider_fee_total, shift_id, notes, created_by)
                VALUES (@id, @branchId, @docDate, @no, 'draft', 'receipt', 'C', @customerId,
                        (SELECT name_ar FROM customers WHERE id = @customerId), @treasuryId,
                        @groupGross, @groupFee, @groupProviderFee,
                        (SELECT id FROM cashier_shifts
                         WHERE branch_id = @branchId
                           AND (status = 'open'
                                OR (status = 'closed' AND review_status = 'pending'))
                         ORDER BY (status = 'open') DESC, opened_at DESC LIMIT 1),
                        @notes, @userId)
                """, new { id, branchId = input.BranchId, docDate, no,
                    customerId = input.CustomerId, treasuryId = group.Key, groupGross,
                    groupFee, groupProviderFee, notes = input.Notes, userId }, tx,
                cancellationToken: ct));

            var lineNo = 0;
            var gl = new List<EntryLine>();
            foreach (var row in rows)
            {
                lineNo++;
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO voucher_lines (voucher_id, line_no, treasury_method_id, amount,
                        fee_amount, reference)
                    VALUES (@id, @lineNo, @methodId, @amount, @fee, NULL)
                    """, new { id, lineNo, methodId = row.MethodId, amount = row.Amount,
                        fee = row.Fee }, tx, cancellationToken: ct));

                gl.Add(new EntryLine(row.ClearingAccountId ?? row.AccountId, row.Collected, 0));
                // عمولة العميل وعمولة المزود تُرحَّلان عند مراجعة الشفت بالإشارة الصحيحة.
            }
            gl.Add(new EntryLine(await NeedAsync(connection, tx, PostingKeys.CustomerAdvances, ct),
                0, groupCollected, input.CustomerId));

            if (!input.DraftOnly)
            {
                var entryId = await PostEntryAsync(connection, tx,
                    rows[0].TreasuryType == TreasuryTypes.Cash ? "cash" : "bank", input.BranchId,
                    docDate, no, $"تحصيل خدمات محجوزة {no}", gl, userId, "voucher", id, ct);

                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE vouchers SET status = 'posted', doc_no = @no, posted_at = now(),
                        posted_by = @userId, journal_entry_id = @entryId WHERE id = @id
                    """, new { no, userId, entryId, id }, tx, cancellationToken: ct));
            }
            vouchers.Add((id, no, groupCollected));
        }

        // توزيع المبلغ المحصل (قد يكون جزئيًا) على الحجوزات المحددة بحدود المتبقي لكل حجز.
        var voucherIndex = 0;
        var voucherRemaining = vouchers.Count == 0 ? 0 : vouchers[0].Collected;
        var collectedRemaining = Math.Round(Math.Min(
            collectedTotal - advanceTotal, bookingTotal - useTotal), 2,
            MidpointRounding.AwayFromZero);
        var cashAllocated = new Dictionary<Guid, decimal>();
        foreach (var line in lines)
        {
            if (collectedRemaining <= 0) break;
            var isInvoice = string.Equals(line.Kind, "invoice", StringComparison.OrdinalIgnoreCase);
            // المسودة تُخصَّص على الحجوزات (لتخفيض غير المسدد) بلا أي ترحيل محاسبي،
            // ولا تُخصَّص على الفواتير (لا أثر محاسبي قبل الترحيل) — 0095.
            if (input.DraftOnly && isInvoice) continue;
            var cap = Math.Round(line.Amount, 2, MidpointRounding.AwayFromZero);
            var amount = Math.Min(cap, collectedRemaining);
            cashAllocated[line.BookingId] = amount;
            collectedRemaining = Math.Round(collectedRemaining - amount, 2,
                MidpointRounding.AwayFromZero);
            while (amount > 0)
            {
                var take = Math.Min(amount, voucherRemaining);
                var allocationVoucherId = vouchers[voucherIndex].Id;
                if (isInvoice)
                {
                    // فاتورة/خدمة منفذة صارت إيراداً: تُخصَّص عليها دفعة العميل.
                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO document_allocations (source_voucher_id, target_document_id, amount)
                        VALUES (@allocationVoucherId, @documentId, @amount)
                        ON CONFLICT (source_voucher_id, target_document_id)
                        DO UPDATE SET amount = document_allocations.amount + EXCLUDED.amount
                        """, new { allocationVoucherId, documentId = line.BookingId, amount = take }, tx,
                        cancellationToken: ct));
                    await connection.ExecuteAsync(new CommandDefinition("""
                        UPDATE commercial_documents SET allocated_total = allocated_total + @take
                        WHERE id = @documentId
                        """, new { take, documentId = line.BookingId }, tx, cancellationToken: ct));
                }
                else
                {
                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO booking_payments (booking_id, voucher_id, amount, created_by, notes)
                        VALUES (@bookingId, @voucherId, @amount, @userId, @notes)
                        """, new { bookingId = line.BookingId, voucherId = allocationVoucherId,
                            amount = take, userId,
                            notes = input.Notes }, tx, cancellationToken: ct));
                }
                amount -= take;
                voucherRemaining -= take;
                if (amount > 0)
                {
                    voucherIndex++;
                    voucherRemaining = vouchers[voucherIndex].Collected;
                }
            }
        }

        // ذيل الصافي بعد تخصيص الحجوزات هو الزيادة المؤكدة صراحةً:
        // حركة دفعة مقدمة غير مخصصة على سندها، لا تخصيص صامت — 0358.
        var advanceRemaining = advanceTotal;
        for (var i = voucherIndex; i < vouchers.Count && advanceRemaining > 0; i++)
        {
            var available = i == voucherIndex ? voucherRemaining : vouchers[i].Collected;
            var advanceAmount = Math.Min(available, advanceRemaining);
            if (advanceAmount <= 0) continue;
            await UnallocatedAdvanceLedger.InsertDepositAsync(connection, tx,
                input.BranchId, input.CustomerId, vouchers[i].Id, advanceAmount,
                UnallocatedAdvanceLedger.CollectionExcess, userId, ct);
            advanceRemaining = Math.Round(advanceRemaining - advanceAmount, 2,
                MidpointRounding.AwayFromZero);
        }
        if (advanceRemaining != 0)
            throw new ValidationAppException("validation.unallocated_advance_amount");

        // الاستخدام يغطي باقي كل سطر بعد النقدي، من رصيد الفرع وحده.
        await UnallocatedAdvanceLedger.AllocateAsync(connection, tx, input.BranchId,
            input.CustomerId, useTotal,
            lines.Select(l => new UnallocatedAdvanceLedger.AllocationTarget(
                l.BookingId,
                string.Equals(l.Kind, "invoice", StringComparison.OrdinalIgnoreCase),
                Math.Round(l.Amount - cashAllocated.GetValueOrDefault(l.BookingId), 2,
                    MidpointRounding.AwayFromZero))).ToList(),
            userId, ct);

        await tx.CommitAsync(ct);
        return new BookingCollectionResult
        {
            VoucherId = vouchers.Count == 0 ? Guid.Empty : vouchers[0].Id,
            VoucherNo = vouchers.Count == 0 ? null : vouchers[0].No,
            Total = Math.Round(collectedTotal + useTotal, 2,
                MidpointRounding.AwayFromZero),
            Fee = feeTotal, Bookings = lines.Count,
            UnallocatedAdvanceAmount = advanceTotal,
            UnallocatedAdvanceUseAmount = useTotal
        };
    }
}
