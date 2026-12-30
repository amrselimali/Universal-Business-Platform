using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class BookingSettlementRepository
{
    public async Task<BookingSettlementResult> CreateAsync(Guid settlementId, Guid voucherId,
        BookingSettlementInput input, Guid userId, CancellationToken ct = default)
    {
        var isNewBooking = string.Equals(input.SettlementType,
            BookingSettlementTypes.NewBooking, StringComparison.OrdinalIgnoreCase);
        // تحويل إلى دفعة مقدمة غير مخصصة — 0365: بلا خزينة وبلا نقد.
        var isAdvance = string.Equals(input.SettlementType,
            BookingSettlementTypes.UnallocatedAdvance,
            StringComparison.OrdinalIgnoreCase);
        // تسوية على حساب محاسبي مختار — 0366: بلا خزينة وبلا نقد.
        var isAccount = string.Equals(input.SettlementType,
            BookingSettlementTypes.Account, StringComparison.OrdinalIgnoreCase);
        // تحويل لفرع آخر على الجاري بين الفرعين — 0379: بلا خزينة وبلا نقد.
        var isBranchTransfer = string.Equals(input.SettlementType,
            BookingSettlementTypes.BranchTransfer, StringComparison.OrdinalIgnoreCase);
        var newBookingLines = input.NewBookingLines
            .Where(l => l.ItemId != Guid.Empty).ToList();
        if (isNewBooking && newBookingLines.Count == 0 && input.NewBookingItemId != Guid.Empty)
            newBookingLines.Add(new NewBookingLineInput
            {
                ItemId = input.NewBookingItemId, UnitId = input.NewBookingUnitId,
                Quantity = input.NewBookingQuantity, UnitPrice = input.NewBookingUnitPrice
            });
        if (input.BranchId == Guid.Empty || input.CustomerId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (!isNewBooking && !isAdvance && !isAccount && !isBranchTransfer && input.TreasuryId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (isAccount && input.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.account_required");
        if (isNewBooking && (newBookingLines.Count == 0 ||
                             newBookingLines.Any(l => l.Quantity <= 0 || l.UnitPrice < 0)))
            throw new ValidationAppException("validation.required_fields");
        var advanceUse = Math.Round(input.UnallocatedAdvanceUseAmount, 2,
            MidpointRounding.AwayFromZero);
        if (advanceUse < 0 || (advanceUse > 0 && !isNewBooking))
            throw new ValidationAppException("validation.unallocated_advance_amount");
        var transferAdvance = Math.Round(input.TransferUnallocatedAdvanceAmount, 2,
            MidpointRounding.AwayFromZero);
        if (transferAdvance < 0 || (transferAdvance > 0 && !isBranchTransfer))
            throw new ValidationAppException("validation.unallocated_advance_amount");
        // بلا سطور قديمة تجوز التسوية فقط لاستخدام الدفعة غير المخصصة
        // في خدمة جديدة — 0361، أو لنقلها وحدها لفرع آخر — 0379.
        if (input.Lines.Count == 0 && advanceUse <= 0 && transferAdvance <= 0)
            throw new ValidationAppException("validation.document_has_no_lines");
        if (input.Lines.Select(l => l.BookingLineId).Distinct().Count() != input.Lines.Count)
            throw new ValidationAppException("validation.booking_duplicate_line");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var customer = await connection.QuerySingleOrDefaultAsync<(Guid Id, string Name)>(
            new CommandDefinition("SELECT id, name_ar FROM customers WHERE id = @id AND is_active",
                new { id = input.CustomerId }, tx, cancellationToken: ct));
        if (customer.Id == Guid.Empty)
            throw new NotFoundAppException("validation.customer_not_found");

        BranchTransferContext? branchTransfer = null;
        if (isBranchTransfer)
            branchTransfer = await ValidateBranchTransferAsync(connection, tx,
                input, ct);

        SettlementAccountRow? settlementAccount = null;
        if (isAccount)
        {
            settlementAccount = await connection.QuerySingleOrDefaultAsync<SettlementAccountRow>(
                new CommandDefinition("""
                    SELECT id AS Id, account_type AS AccountType,
                           cost_center_policy AS CostCenterPolicy
                    FROM accounts
                    WHERE id = @id AND is_active AND NOT is_group
                    """, new { id = input.AccountId }, tx, cancellationToken: ct));
            // حساب مورد أو مركز تكلفة إجباري لا يقبل قيد التسوية بلا طرف/مركز.
            if (settlementAccount.Id == Guid.Empty ||
                settlementAccount.AccountType == AccountTypes.LiabilityPayable ||
                settlementAccount.CostCenterPolicy == CostCenterPolicies.Required)
                throw new ValidationAppException("validation.account_not_postable");
        }

        TreasuryRow? treasury = null;
        if (input.TreasuryId != Guid.Empty)
        {
            treasury = await connection.QuerySingleOrDefaultAsync<TreasuryRow>(new CommandDefinition("""
                SELECT t.id AS Id, t.branch_id AS BranchId, t.account_id AS AccountId,
                       t.name_ar AS Name, t.treasury_type AS TreasuryType,
                       (SELECT m.id FROM treasury_methods m
                        WHERE m.treasury_id = t.id AND m.is_active
                        ORDER BY (m.code = 'DEFAULT') DESC, m.code LIMIT 1) AS MethodId
                FROM treasuries t
                WHERE t.id = @treasuryId AND (t.is_company_wide OR t.branch_id = @branchId
                      OR EXISTS (SELECT 1 FROM treasury_branches tb
                                 WHERE tb.treasury_id = t.id AND tb.branch_id = @branchId))
                  AND t.is_active
                """, new { treasuryId = input.TreasuryId, branchId = input.BranchId }, tx,
                cancellationToken: ct));
            if (treasury.Id == Guid.Empty || treasury.MethodId == Guid.Empty)
                throw new ValidationAppException("validation.treasury_method_not_found");
        }

        var ids = input.Lines.Select(l => l.BookingLineId).ToArray();
        var locked = (await connection.QueryAsync<LockedLine>(new CommandDefinition("""
            SELECT l.id AS BookingLineId, l.booking_id AS BookingId, l.item_id AS ItemId,
                   l.warehouse_id AS WarehouseId,
                   (SELECT i.item_type FROM items i WHERE i.id = l.item_id) AS ItemType,
                   l.quantity AS BookedQty, l.reserved_qty AS RemainingQty,
                   l.unit_price AS UnitPrice, l.delivered_qty AS DeliveredQty,
                   l.invoiced_qty AS InvoicedQty, l.transferred_qty AS TransferredQty,
                   l.settled_qty AS SettledQty,
                   b.booking_date AS BookingDate, b.branch_id AS BranchId,
                   b.customer_id AS CustomerId, b.status AS BookingStatus, b.source AS BookingSource,
                   b.deposit_amount AS DepositAmount,
                   -- المسدد النقدي القابل للاسترداد فقط: التحميل غير النقدي لا يُسترد
                   -- نقداً، والرصيد النقدي المنقول وارداً يخص المستلمة وصادراً يخرج
                   -- من الأصلية حتى لا يُسترد مرتين — 0315.
                   (SELECT COALESCE(SUM(bp.amount), 0) FROM booking_payments bp
                    WHERE bp.booking_id = b.id AND bp.voucher_id IS NOT NULL)
                   + COALESCE((SELECT SUM(cash_paid_amount)
                               FROM service_transfer_paid_allocations
                               WHERE target_booking_id = b.id AND status = 'active'), 0)
                   - COALESCE((SELECT SUM(cash_paid_amount)
                               FROM service_transfer_paid_allocations
                               WHERE source_booking_id = b.id AND status = 'active'), 0)
                       AS PaidAmount,
                   (SELECT COALESCE(SUM(sl.paid_amount), 0) FROM customer_account_settlement_lines sl
                    WHERE sl.booking_id = b.id) AS SettledPaidAmount,
                   -- مجاميع تسويات سابقة على نفس السطر: ما أُخذ فعلًا وما
                   -- رُحّل من إعادة التسعير، حتى لا يتكرر أيٌّ منهما — 0373.
                   COALESCE((SELECT SUM(sl.refund_amount)
                             FROM customer_account_settlement_lines sl
                             WHERE sl.booking_line_id = l.id), 0) AS PriorRefundAmount,
                   COALESCE((SELECT SUM(sl.revenue_adjustment)
                             FROM customer_account_settlement_lines sl
                             WHERE sl.booking_line_id = l.id), 0)
                       AS PriorRevenueAdjustment,
                   COALESCE((SELECT SUM(sl.paid_amount)
                             FROM customer_account_settlement_lines sl
                             WHERE sl.booking_line_id = l.id), 0) AS PriorPaidAmount,
                   b.total_amount AS BookingTotal
            FROM booking_lines l
            JOIN bookings b ON b.id = l.booking_id
            WHERE l.id = ANY(@ids) FOR UPDATE OF l, b
            """, new { ids }, tx, cancellationToken: ct))).ToDictionary(x => x.BookingLineId);
        if (locked.Count != ids.Length)
            throw new ValidationAppException("validation.booking_not_found");

        var calcs = new List<SettlementCalc>();
        foreach (var line in input.Lines)
        {
            if (!locked.TryGetValue(line.BookingLineId, out var row))
                throw new ValidationAppException("validation.booking_not_found");
            if (row.BookingId != line.BookingId || row.CustomerId != input.CustomerId ||
                row.BranchId != input.BranchId ||
                row.BookingSource == BookingSources.Appointment ||
                row.BookingStatus is "draft" or "cancelled" or "reversed")
                throw new ValidationAppException("validation.booking_not_found");
            if (line.ExternalUnitPrice < 0)
                throw new ValidationAppException("validation.price_invalid");
            // كمية التسوية — 0373: بلا قيمة = المتبقية كلها كما قبل، وبقيمة
            // أكبر من صفر وبحد أقصى المتبقية، بلا قصّ صامت. سطر بلا متبقٍ
            // (مستحق مبلغ فقط) كميته صفر كما كان.
            var settlementQty = line.SettlementQty ?? row.RemainingQty;
            if (settlementQty < 0 || settlementQty > row.RemainingQty ||
                (settlementQty == 0 && row.RemainingQty > 0))
                throw new ValidationAppException("validation.settlement_qty_invalid");

            var consumed = Math.Max(row.DeliveredQty, row.InvoicedQty) + row.TransferredQty
                           + row.SettledQty;
            // التحويل «واردًا» يخفض المستهلك (قيمة سالبة) لكنه لا يزيد المسترد؛
            // وإعادة تسعير المنفذ/المحوَّل صادرًا وحدها تدخل المجمع، فالمسوّى
            // سابقًا أُخذ نصيبه فعلًا ولا يُخصم ثانية بسعر اليوم — 0373.
            var executedTransferred = BookingSettlementMath.RefundableConsumed(
                Math.Max(row.DeliveredQty, row.InvoicedQty), row.TransferredQty, 0);
            var lineValue = row.BookedQty * row.UnitPrice;
            // نفس معادلة v_customer_line_paid: نصيب السطر من المسدد الفعلي.
            var paidTotal = Math.Max(row.DepositAmount + row.PaidAmount, 0);
            var paidAlloc = row.BookingTotal > 0
                ? Math.Min(lineValue, Math.Round(paidTotal * lineValue / row.BookingTotal, 2,
                    MidpointRounding.AwayFromZero))
                : 0m;
            // مجمع مستحق المتبقية كلها، والجزئية تأخذ نصيبها التناسبي منه
            // ومن إعادة تسعير المنفذ ومن نصيب المسدد، والباقي يبقى كما هو.
            var pool = BookingSettlementMath.Pool(paidAlloc, line.ExternalUnitPrice,
                executedTransferred, row.PriorRefundAmount);
            var adjustmentPool = Math.Round(executedTransferred *
                    (line.ExternalUnitPrice - row.UnitPrice), 2,
                    MidpointRounding.AwayFromZero) - row.PriorRevenueAdjustment;
            calcs.Add(new SettlementCalc
            {
                BookingId = row.BookingId, BookingLineId = row.BookingLineId, ItemId = row.ItemId,
                BookingDate = row.BookingDate, BookedQty = row.BookedQty, ConsumedQty = consumed,
                SettledQty = settlementQty, UnitPrice = row.UnitPrice,
                ExternalUnitPrice = line.ExternalUnitPrice,
                PaidAmount = BookingSettlementMath.Share(
                    paidAlloc - row.PriorPaidAmount, settlementQty, row.RemainingQty),
                RefundAmount = BookingSettlementMath.Share(pool, settlementQty,
                    row.RemainingQty),
                RevenueAdjustment = BookingSettlementMath.Share(adjustmentPool,
                    settlementQty, row.RemainingQty),
                WarehouseId = row.WarehouseId, ItemType = row.ItemType
            });
        }

        var totalRefund = Math.Round(calcs.Sum(c => c.RefundAmount), 2,
            MidpointRounding.AwayFromZero);
        var totalQty = calcs.Sum(c => c.SettledQty);
        if (!isNewBooking && !isBranchTransfer && totalRefund <= 0)
            throw new ValidationAppException("validation.settlement_total_required");
        Guid? settlementVoucherId = null;
        Guid? newBookingId = null;
        string? newBookingNo = null;
        decimal newBookingTotal = 0;
        if (isNewBooking)
        {
            (newBookingId, newBookingNo, newBookingTotal) = await CreateNewBookingAsync(connection,
                tx, input, newBookingLines, totalRefund, customer.Name, userId, ct);
            // الدفعة غير المخصصة تغطي فرق الخدمة الجديدة فقط؛ الزيادة
            // تبقى رصيداً غير مخصص ولا تُستهلك صامتاً — 0361.
            var difference = Math.Max(newBookingTotal - totalRefund, 0);
            if (advanceUse > difference)
                throw new ValidationAppException("validation.unallocated_advance_amount");
            if (advanceUse > 0)
                await UnallocatedAdvanceLedger.AllocateAsync(connection, tx,
                    input.BranchId, input.CustomerId, advanceUse,
                    new[] { new UnallocatedAdvanceLedger.AllocationTarget(
                        newBookingId!.Value, false, advanceUse) }, userId, ct);
        }

        decimal branchTransferExcess = 0;
        if (isBranchTransfer && calcs.Any(c => c.SettledQty > 0))
        {
            (newBookingId, newBookingNo, newBookingTotal) =
                await CreateBranchTransferBookingAsync(connection, tx, input,
                    calcs, totalRefund, customer.Name, userId, ct);
            branchTransferExcess = Math.Max(totalRefund - newBookingTotal, 0);
        }

        // سطر تسوية الخزينة: العروض الجديدة = المستحق للعميل + المستخدم
        // من الدفعة غير المخصصة + سطر الخزينة (تحصيلاً أو استرداداً).
        var cashAmount = isAdvance || isAccount || isBranchTransfer ? 0
            : isNewBooking
            ? Math.Round(totalRefund + advanceUse - newBookingTotal, 2,
                MidpointRounding.AwayFromZero)
            : totalRefund;
        // تأجيل الفرق: فقط عند شراء خدمة أخرى أكبر من مستحق العميل؛ يُلغى سطر
        // التحصيل والإيصال وقيد الخزينة، ويبقى الفرق مستحقًا على الحجز الجديد
        // (دفعته المقدمة = مستحق العميل فقط كما هي).
        var deferredAmount = 0m;
        if (input.DeferDifference)
        {
            if (!isNewBooking || cashAmount >= 0)
                throw new ValidationAppException("validation.defer_difference_not_applicable");
            deferredAmount = -cashAmount;
            cashAmount = 0;
        }
        var settlementNotes = deferredAmount > 0
            ? (string.IsNullOrWhiteSpace(input.Notes) ? "" : input.Notes.Trim() + " — ") +
              $"تأجيل الفرق المستحق على العميل: {deferredAmount:N2}"
            : input.Notes;
        if (cashAmount != 0 && input.TreasuryId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");

        if (cashAmount != 0)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO vouchers
                    (id, branch_id, doc_date, status, voucher_type, party_type, party_id, party_name,
                     treasury_id, total_amount, fee_total, notes, created_by)
                VALUES (@voucherId, @branchId, @docDate, 'draft', 'receipt', 'C', @customerId,
                        @customerName, @treasuryId, @total, 0, @notes, @userId)
                """, new
            {
                voucherId, branchId = input.BranchId, docDate = input.DocDate.Date,
                customerId = input.CustomerId, customerName = customer.Name,
                treasuryId = input.TreasuryId, total = Math.Abs(cashAmount),
                notes = "ايصال تسوية حساب عميل" +
                        (string.IsNullOrWhiteSpace(input.Notes) ? "" : " — " + input.Notes.Trim()),
                userId
            }, tx, cancellationToken: ct));

            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO voucher_lines (voucher_id, line_no, treasury_method_id, amount, fee_amount)
                VALUES (@voucherId, 1, @methodId, @total, 0)
                """, new { voucherId, methodId = treasury!.MethodId, total = Math.Abs(cashAmount) },
                tx, cancellationToken: ct));
            settlementVoucherId = voucherId;
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_account_settlements
                (id, branch_id, customer_id, treasury_id, voucher_id, new_booking_id, account_id,
                 target_branch_id, target_customer_id, transfer_advance_amount,
                 doc_date, status, settlement_type, total_refund, total_settled_qty, notes,
                 created_by)
            VALUES (@settlementId, @branchId, @customerId, @treasuryId, @voucherId,
                    @newBookingId, @accountId, @targetBranchId, @targetCustomerId,
                    @transferAdvance, @docDate, 'draft', @settlementType, @total,
                    @totalQty, @notes, @userId)
            """, new
        {
            settlementId, branchId = input.BranchId, customerId = input.CustomerId,
            treasuryId = isAdvance || isAccount || isBranchTransfer ||
                    deferredAmount > 0 ||
                    input.TreasuryId == Guid.Empty
                    ? (Guid?)null : input.TreasuryId,
            voucherId = settlementVoucherId, newBookingId,
            accountId = isAccount ? input.AccountId : (Guid?)null,
            targetBranchId = isBranchTransfer ? input.TargetBranchId : (Guid?)null,
            targetCustomerId = isBranchTransfer ? input.TargetCustomerId : (Guid?)null,
            transferAdvance = isBranchTransfer ? transferAdvance : 0,
            docDate = input.DocDate.Date,
            settlementType = isBranchTransfer ? BookingSettlementTypes.BranchTransfer
                : isAccount ? BookingSettlementTypes.Account
                : isAdvance ? BookingSettlementTypes.UnallocatedAdvance
                : isNewBooking ? BookingSettlementTypes.NewBooking
                : BookingSettlementTypes.Refund,
            total = totalRefund, totalQty, notes = settlementNotes, userId
        }, tx, cancellationToken: ct));

        if (isAdvance)
            await UnallocatedAdvanceLedger.InsertSettlementDepositAsync(connection,
                tx, input.BranchId, input.CustomerId, settlementId, totalRefund,
                userId, ct);

        if (isBranchTransfer)
            await TransferUnallocatedAdvanceAsync(connection, tx, input,
                settlementId, transferAdvance, branchTransferExcess, userId, ct);

        if (cashAmount != 0)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO customer_account_settlement_cash_lines
                    (settlement_id, line_no, treasury_id, amount, direction)
                VALUES (@settlementId, 1, @treasuryId, @amount, @direction)
                """, new
            {
                settlementId, treasuryId = input.TreasuryId, amount = Math.Abs(cashAmount),
                direction = cashAmount > 0 ? "refund" : "collect"
            }, tx, cancellationToken: ct));
        }

        // فرق شراء خدمة أخرى محصّل فعلاً (ليس تأجيلاً): تخصيصه على الحجز
        // الجديد بنفس إيصال التحصيل داخل المعاملة نفسها، بلا تحصيل أو قيد أو
        // حركة خزينة جديدة — 0323. عند التأجيل cashAmount صفر فلا تخصيص،
        // وعند التساوي/الأصغر cashAmount غير سالب فلا تخصيص أيضاً.
        if (isNewBooking && cashAmount < 0 && newBookingId.HasValue &&
            settlementVoucherId.HasValue)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO booking_payments
                    (booking_id, voucher_id, amount, created_by, notes,
                     allocation_kind, source_settlement_id)
                VALUES (@bookingId, @voucherId, @amount, @userId,
                        'فرق تسوية شراء خدمة أخرى', 'settlement_difference',
                        @settlementId)
                """, new
            {
                bookingId = newBookingId.Value, voucherId = settlementVoucherId.Value,
                amount = -cashAmount, userId, settlementId
            }, tx, cancellationToken: ct));
        }

        var lineNo = 0;
        foreach (var calc in calcs)
        {
            lineNo++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO customer_account_settlement_lines
                    (settlement_id, line_no, booking_id, booking_line_id, item_id, booking_date,
                     booked_qty, consumed_qty, settled_qty, booked_unit_price,
                     external_unit_price, paid_amount, refund_amount, revenue_adjustment, note)
                VALUES
                    (@settlementId, @lineNo, @BookingId, @BookingLineId, @ItemId, @BookingDate,
                     @BookedQty, @ConsumedQty, @SettledQty, @UnitPrice,
                     @ExternalUnitPrice, @PaidAmount, @RefundAmount, @RevenueAdjustment,
                     'تسوية حساب عميل')
                """, new
            {
                settlementId, lineNo, calc.BookingId, calc.BookingLineId, calc.ItemId,
                calc.BookingDate, calc.BookedQty, calc.ConsumedQty, calc.SettledQty,
                calc.UnitPrice, calc.ExternalUnitPrice, calc.PaidAmount, calc.RefundAmount,
                calc.RevenueAdjustment
            }, tx, cancellationToken: ct));

            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE booking_lines
                SET reserved_qty = GREATEST(reserved_qty - @qty, 0),
                    settled_qty = settled_qty + @qty
                WHERE id = @id
                """, new { qty = calc.SettledQty, id = calc.BookingLineId }, tx,
                cancellationToken: ct));
            // تحرير حجز المخزون بقدر كمية التسوية وحدها للبضاعة، فيبقى
            // حجز الكمية الباقية كما هو — 0373.
            if (calc.ItemType == "GOODS" && calc.SettledQty > 0)
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE stock_balances
                    SET reserved_qty = GREATEST(reserved_qty - @qty, 0),
                        updated_at = now()
                    WHERE item_id = @itemId AND warehouse_id = @warehouseId
                    """, new { qty = calc.SettledQty, itemId = calc.ItemId,
                        warehouseId = calc.WarehouseId }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO reservation_adjustments
                    (booking_id, booking_line_id, kind, quantity, amount, voucher_id, note,
                     created_by)
                VALUES (@bookingId, @bookingLineId, 'SETTLEMENT', @qty, @amount, @voucherId,
                        'تسوية حساب عميل', @userId)
                """, new
            {
                bookingId = calc.BookingId, bookingLineId = calc.BookingLineId,
                qty = calc.SettledQty, amount = Math.Max(calc.RefundAmount, 0),
                voucherId = settlementVoucherId, userId
            }, tx, cancellationToken: ct));
        }

        foreach (var group in calcs.GroupBy(c => c.BookingId))
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE bookings SET settled_amount = settled_amount + @amount WHERE id = @id
                """, new { amount = group.Sum(x => x.SettledQty * x.UnitPrice), id = group.Key },
                tx, cancellationToken: ct));

        if (isBranchTransfer)
        {
            // قيدا الجاري مرحّلان فورًا والتسوية مرحّلة، فلا سند ولا شفت
            // يرحّل شيئًا لاحقًا — 0379.
            var (sourceEntryId, targetEntryId) =
                await CreateBranchTransferJournalsAsync(connection, tx,
                    settlementId, input, branchTransfer!, customer.Name, calcs,
                    totalRefund, transferAdvance, userId, ct);
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE customer_account_settlements
                SET status = 'posted', posted_at = now(), posted_by = @userId,
                    journal_entry_id = @sourceEntryId,
                    target_journal_entry_id = @targetEntryId
                WHERE id = @settlementId AND status = 'draft'
                """, new { settlementId, userId, sourceEntryId, targetEntryId },
                tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
            return new BookingSettlementResult
            {
                SettlementId = settlementId, VoucherId = Guid.Empty,
                NewBookingId = newBookingId, NewBookingNo = newBookingNo,
                TotalRefund = totalRefund, TotalSettledQty = totalQty,
                LinesCount = calcs.Count
            };
        }

        var journalEntryId = await CreateDraftJournalAsync(connection, tx, settlementId,
            settlementVoucherId ?? settlementId,
            settlementVoucherId.HasValue ? "voucher" : "manual", input, customer.Name, treasury,
            calcs, cashAmount, userId, ct,
            isAccount ? settlementAccount : null,
            isAccount ? totalRefund : 0);
        if (isAccount)
        {
            // لا سند ولا شفت يرحّل القيد لاحقًا، فيُرحَّل الآن داخل المعاملة
            // نفسها وتُعلَّم التسوية مرحّلة — 0366.
            if (!journalEntryId.HasValue)
                throw new ValidationAppException("validation.entry_not_balanced");
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_gl_post_entry(@entryId, @userId)",
                new { entryId = journalEntryId.Value, userId }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE customer_account_settlements
                SET status = 'posted', posted_at = now(), posted_by = @userId
                WHERE id = @settlementId AND status = 'draft'
                """, new { settlementId, userId }, tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
        return new BookingSettlementResult
        {
            SettlementId = settlementId, VoucherId = settlementVoucherId ?? Guid.Empty,
            NewBookingId = newBookingId, NewBookingNo = newBookingNo,
            TotalRefund = totalRefund, UnallocatedAdvanceUseAmount = advanceUse,
            TotalSettledQty = totalQty, LinesCount = calcs.Count
        };
    }
}
