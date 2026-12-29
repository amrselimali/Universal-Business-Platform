using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class ShiftEditRepository
{
    /// <summary>
    /// حذف عملية تنفيذ مباشر مكررة بتحصيلها من «تعديل بيانات الشفت» فقط،
    /// بصلاحية «تعديل خدمة منفذة» الحالية (تُفرض في الخدمة). في معاملة
    /// واحدة: عكس التنفيذ بلا معدّل يعيد الكمية والمخزون والتكلفة
    /// والبلصات وقيدا عكس الإيراد والتكلفة عند الترحيل، وإلغاء بند
    /// الحجز المكرر ومستحقه، وعكس إيصال التحصيل المخصص على الحجز
    /// وتخصيصاته وحركات الدفعة غير المخصصة، واستبعاد العمولة لأن
    /// الأصل معكوس والعكسي مستبعد من حساباتها. لقطة الشفت المعتمد
    /// المجمدة لا تُمس (تجديد لقطة المراجعة في DeleteLineAsync) والفرق
    /// يظهر في الشفت المفتوح الحالي. يُرفض إن ارتبطت العملية بتسوية أو
    /// تحويل أو تحصيل على حساب أو دورة مرتبات مرحّلة تغطي تاريخها.
    /// </summary>
    private static async Task<ShiftLineDeleteResult> DeleteOperationAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineDeleteInput input,
        Guid userId, CancellationToken ct)
    {
        if (input.LineId is not { } lineId)
            throw new ValidationAppException("validation.required_fields");
        var e = await connection.QuerySingleOrDefaultAsync<EditExecutionRow>(
            new CommandDefinition("""
            SELECT be.id AS Id, be.status AS Status, be.execution_type AS ExecutionType,
                   be.is_reversed AS IsReversed, be.shift_id AS ShiftId,
                   be.branch_id AS BranchId, be.booking_id AS BookingId,
                   b.customer_id AS CustomerId, i.execution_mode AS ExecutionMode,
                   be.execution_date AS ExecutionDate, el.id AS LineId,
                   el.booking_line_id AS BookingLineId, el.quantity AS Quantity,
                   el.unit_price AS UnitPrice, el.employee_id AS EmployeeId,
                   el.net_amount AS NetAmount, el.tax_amount AS TaxAmount,
                   el.total_amount AS TotalAmount, el.cost_total AS CostTotal,
                   el.meter_units AS MeterUnits, el.unit_cost AS UnitCost,
                   el.metered_asset_id AS MeteredAssetId, i.is_metered AS ItemIsMetered,
                   i.metered_asset_id AS ItemMeteredAssetId, el.item_id AS ItemId,
                   el.unit_id AS UnitId, el.warehouse_id AS WarehouseId,
                   bl.quantity AS BookedQty, bl.delivered_qty AS DeliveredQty,
                   b.status AS BookingStatus, bl.cancelled_qty AS CancelledQty
            FROM booking_executions be
            JOIN booking_execution_lines el ON el.execution_id = be.id
            JOIN booking_lines bl ON bl.id = el.booking_line_id
            JOIN bookings b ON b.id = be.booking_id
            JOIN items i ON i.id = el.item_id
            WHERE be.id = @docId AND el.id = @lineId
            FOR UPDATE OF be, el, bl, b
            """, new { docId = input.DocId, lineId }, tx, cancellationToken: ct))
            ?? throw new NotFoundAppException();

        // ملحق الجلسة يُحذف وحده بعكس تنفيذه وإيصاله دون الأصل — 0374.
        if (await TryDeleteSupplementAsync(connection, tx, e, userId, ct) is { } supplementDeleted)
            return supplementDeleted;
        // جلسة أصلية لها ملحق نشط لا تُحذف قبل حذف ملحقها.
        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT 1 FROM booking_session_supplements
                               WHERE original_execution_id = @id AND status = 'active')
                """, new { id = e.Id }, tx, cancellationToken: ct)))
            throw new ValidationAppException("validation.supplement_delete_first");

        if ((!input.KeepPayment && !ItemExecutionModes.IsDirect(e.ExecutionMode)) || e.IsReversed ||
            e.ExecutionType == ExecutionTypes.Reversal ||
            e.Status is not (ExecutionStatuses.Draft or ExecutionStatuses.Posted))
            throw new ValidationAppException("validation.shift_delete_execution_line");
        var hasChild = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM booking_executions
                           WHERE parent_execution_id = @id AND execution_type = 'REVERSAL')
            """, new { id = e.Id }, tx, cancellationToken: ct));
        if (hasChild)
            throw new ValidationAppException("validation.shift_delete_execution_line");

        var links = (await connection.QueryAsync<DeleteLinkRow>(new CommandDefinition("""
            SELECT 'تسوية حساب' AS Label, count(*)::int AS Count, 0::numeric AS Amount
            FROM customer_account_settlement_lines WHERE booking_line_id = @lineId
            UNION ALL SELECT 'تحويل خدمات', count(*)::int, 0::numeric
            FROM service_transfer_lines WHERE from_booking_line_id = @lineId
            UNION ALL SELECT 'تحصيل على حساب', count(*)::int, 0::numeric
            FROM booking_charges
            WHERE booking_line_id = @lineId AND status <> 'cancelled'
            UNION ALL SELECT 'دورة مرتبات مرحّلة', count(*)::int, 0::numeric
            FROM payroll_runs r
            JOIN payroll_results res ON res.payroll_run_id = r.id
            WHERE res.employee_id = @employeeId
              AND r.status IN ('posted', 'partially_paid', 'paid', 'closed')
              AND @date BETWEEN r.variables_from AND r.variables_to
            """, new { lineId = e.BookingLineId, employeeId = e.EmployeeId,
                date = e.ExecutionDate }, tx, cancellationToken: ct)))
            .Where(r => r.Count > 0).Select(DeleteLinkRow.ToText).ToList();
        if (links.Count > 0)
            throw DeleteBlocked("validation.shift_delete_line_in_use", links);

        var targetShiftId = await ResolveExecutionShiftAsync(connection, tx, e, ct);

        // عكس التنفيذ بلا معدّل: يعيد الكمية والمخزون والتكلفة والبلصات،
        // وقيداه عند الترحيل عكس الإيراد والتكلفة.
        var reversalStatus = e.Status == ExecutionStatuses.Posted
            ? ExecutionStatuses.Draft : ExecutionStatuses.Cancelled;
        var reversalId = await InsertExecutionAsync(connection, tx, e,
            ExecutionTypes.Reversal, e.Id, targetShiftId, reversalStatus, null, userId, ct);
        await InsertExecutionLineAsync(connection, tx, reversalId, e, -e.Quantity,
            -e.NetAmount, -e.TaxAmount, -e.TotalAmount, -e.CostTotal, -e.MeterUnits,
            e.UnitPrice, e.EmployeeId, e.MeteredAssetId, ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_executions
            SET is_reversed = true, reversed_at = now(),
                status = CASE WHEN status = 'draft' THEN 'cancelled' ELSE status END
            WHERE id = @id
            """, new { id = e.Id }, tx, cancellationToken: ct));

        if (input.KeepPayment)
        {
            // حذف السطر فقط: الكمية تعود متبقية على بند الحجز القائم،
            // والسداد وتخصيصه لا يُمسان. الحجز الملغي وحده يحوّل سداده
            // لدفعة مقدمة غير مخصصة أدناه.
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE booking_lines
                SET delivered_qty = GREATEST(delivered_qty - @qty, 0),
                    reserved_qty = CASE WHEN warehouse_id IS NULL THEN reserved_qty
                        ELSE LEAST(quantity - cancelled_qty, reserved_qty + @qty) END
                WHERE id = @id
                """, new { qty = e.Quantity, id = e.BookingLineId }, tx,
                cancellationToken: ct));
            if (e.WarehouseId is { } keepWarehouseId && e.BookingStatus != "cancelled")
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE stock_balances
                    SET reserved_qty = reserved_qty + @qty, updated_at = now()
                    WHERE item_id = @itemId AND warehouse_id = @warehouseId
                    """, new { qty = e.Quantity, itemId = e.ItemId,
                        warehouseId = keepWarehouseId }, tx, cancellationToken: ct));
            if (e.BookingStatus != "cancelled")
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE bookings b
                    SET status = CASE
                            WHEN NOT EXISTS (SELECT 1 FROM booking_lines l
                                             WHERE l.booking_id = b.id
                                               AND (l.quantity - l.delivered_qty
                                                    - l.cancelled_qty) > 0)
                                THEN 'completed'
                            WHEN NOT EXISTS (SELECT 1 FROM booking_lines l
                                             WHERE l.booking_id = b.id
                                               AND l.delivered_qty > 0)
                                THEN 'confirmed'
                            ELSE 'partially_delivered' END,
                        updated_by = @userId
                    WHERE b.id = @bookingId
                    """, new { bookingId = e.BookingId, userId }, tx,
                    cancellationToken: ct));
            else
                await ConvertBookingPaymentToUnallocatedAsync(connection, tx, e, userId, ct);
        }
        else
        {
        // إلغاء بند الحجز المكرر ومستحقه: المنفذ يعود والمتبقي يُلغى.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_lines
            SET delivered_qty = GREATEST(delivered_qty - @qty, 0),
                reserved_qty = 0,
                cancelled_qty = quantity
            WHERE id = @id
            """, new { qty = e.Quantity, id = e.BookingLineId }, tx,
            cancellationToken: ct));
        if (e.WarehouseId is { } warehouseId)
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE stock_balances
                SET reserved_qty = GREATEST(reserved_qty - @qty, 0), updated_at = now()
                WHERE item_id = @itemId AND warehouse_id = @warehouseId
                """, new { qty = e.Quantity, itemId = e.ItemId, warehouseId }, tx,
                cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings b
            SET status = CASE
                    WHEN NOT EXISTS (SELECT 1 FROM booking_lines l
                                     WHERE l.booking_id = b.id
                                       AND l.cancelled_qty < l.quantity)
                        THEN 'cancelled'
                    WHEN NOT EXISTS (SELECT 1 FROM booking_lines l
                                     WHERE l.booking_id = b.id
                                       AND (l.quantity - l.delivered_qty
                                            - l.cancelled_qty) > 0)
                        THEN 'completed'
                    ELSE 'partially_delivered' END,
                updated_by = @userId
            WHERE b.id = @bookingId
            """, new { bookingId = e.BookingId, userId }, tx, cancellationToken: ct));
        }

        // عكس إيصالات التحصيل المخصصة على الحجز المكرر وحده.
        var vouchers = input.KeepPayment ? new List<(Guid Id, string Status, Guid TreasuryId, decimal Total, decimal ProviderFee)>() : (await connection.QueryAsync<(Guid Id, string Status,
            Guid TreasuryId, decimal Total, decimal ProviderFee)>(new CommandDefinition("""
            SELECT v.id AS Id, v.status AS Status, v.treasury_id AS TreasuryId,
                   v.total_amount AS Total, v.provider_fee_total AS ProviderFee
            FROM vouchers v
            WHERE v.id IN (SELECT voucher_id FROM booking_payments
                           WHERE booking_id = @bookingId)
              AND v.voucher_type = 'receipt'
              AND NOT v.is_reversed AND v.receipt_type <> 'REVERSAL'
              AND v.status IN ('draft', 'posted')
            FOR UPDATE OF v
            """, new { bookingId = e.BookingId }, tx, cancellationToken: ct))).ToList();
        var immediatePost = new List<Guid>();
        foreach (var v in vouchers)
        {
            await VoucherAllocationCap.DeleteAllAllocationsAsync(connection, tx, v.Id, ct);
            if (v.Status == VoucherStatuses.Draft)
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    DELETE FROM journal_entry_lines WHERE entry_id IN
                        (SELECT id FROM journal_entries
                         WHERE source_type = 'voucher' AND source_id = @id
                           AND status = 'draft');
                    DELETE FROM journal_entries
                    WHERE source_type = 'voucher' AND source_id = @id AND status = 'draft';
                    DELETE FROM vouchers WHERE id = @id AND status = 'draft'
                    """, new { id = v.Id }, tx, cancellationToken: ct));
            }
            else
            {
                var reversalVoucherId = Guid.CreateVersion7();
                var docNo = await connection.ExecuteScalarAsync<string>(
                    new CommandDefinition("""
                    SELECT next_document_number('RCV'::varchar, @branchId::uuid,
                                                current_date, 'RCV'::varchar, 6::smallint)
                    """, new { branchId = e.BranchId }, tx, cancellationToken: ct));
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO vouchers
                        (id, branch_id, doc_date, doc_no, status, voucher_type, party_type,
                         party_id, party_name, treasury_id, total_amount, fee_total,
                         provider_fee_total, receipt_type, parent_receipt_id, shift_id,
                         notes, created_by)
                    SELECT @reversalId, branch_id, current_date, @docNo, 'draft',
                           voucher_type, party_type, party_id, party_name, treasury_id,
                           -total_amount, -fee_total, -provider_fee_total, 'REVERSAL',
                           id, @shiftId, 'عكس إيصال — حذف عملية مكررة', @userId
                    FROM vouchers WHERE id = @id
                    """, new { reversalId = reversalVoucherId, docNo, shiftId = targetShiftId,
                        userId, id = v.Id }, tx, cancellationToken: ct));
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO voucher_lines
                        (voucher_id, line_no, treasury_method_id, amount, fee_amount, reference)
                    SELECT @reversalId, line_no, treasury_method_id, -amount, -fee_amount,
                           reference
                    FROM voucher_lines WHERE voucher_id = @id
                    """, new { reversalId = reversalVoucherId, id = v.Id }, tx,
                    cancellationToken: ct));
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE vouchers SET is_reversed = true, reversed_at = now(),
                        updated_at = now(), updated_by = @userId
                    WHERE id = @id
                    """, new { id = v.Id, userId }, tx, cancellationToken: ct));
                if (targetShiftId is null) immediatePost.Add(reversalVoucherId);
            }
            if (targetShiftId is { } openShiftId && await connection
                    .ExecuteScalarAsync<bool>(new CommandDefinition("""
                        SELECT EXISTS (SELECT 1 FROM cashier_shifts
                                       WHERE id = @id AND status = 'open')
                        """, new { id = openShiftId }, tx, cancellationToken: ct)))
                await OperatingExpenseRepository.EnsureAvailableAfterEditAsync(
                    connection, tx, v.TreasuryId, e.BranchId, v.Total - v.ProviderFee, ct);
        }

        if (targetShiftId is null && reversalStatus == ExecutionStatuses.Draft)
        {
            var allowNegative = await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition(
                    "SELECT allow_negative_stock FROM app_settings LIMIT 1",
                    transaction: tx, cancellationToken: ct));
            await BookingExecutionRepository.PostExecutionCoreAsync(connection, tx,
                reversalId, userId, allowNegative, ct);
        }
        return new ShiftLineDeleteResult { Deleted = true, ImmediatePostVoucherIds = immediatePost };
    }

    /// <summary>
    /// حجز ملغي لا يبقى عليه سداد: تخصيصاته تتحول لدفعة مقدمة غير
    /// مخصصة باسم العميلة في فرع الحجز بلا حركة خزينة. السداد العادي
    /// ينشئ حركة إيداع بسنده نفسه، وسداد كان أصلًا من رصيد غير مخصص
    /// تُعكس حركة تخصيصه فيعود رصيده، ثم يُحذف التخصيص على الحجز
    /// فلا ازدواج.
    /// </summary>
    private static async Task ConvertBookingPaymentToUnallocatedAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, EditExecutionRow e,
        Guid userId, CancellationToken ct)
    {
        var payments = (await connection.QueryAsync<(Guid VoucherId, decimal Amount,
            string? Kind)>(new CommandDefinition("""
            SELECT voucher_id AS VoucherId, amount AS Amount,
                   allocation_kind AS Kind
            FROM booking_payments WHERE booking_id = @bookingId AND amount > 0
            FOR UPDATE
            """, new { bookingId = e.BookingId }, tx, cancellationToken: ct))).ToList();
        foreach (var pay in payments)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE FROM booking_payments
                WHERE booking_id = @bookingId AND voucher_id = @voucherId
                """, new { bookingId = e.BookingId, voucherId = pay.VoucherId }, tx,
                cancellationToken: ct));
            if (pay.Kind == "unallocated_advance")
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE customer_unallocated_advance_movements
                    SET status = 'reversed', updated_at = now()
                    WHERE booking_id = @bookingId AND voucher_id = @voucherId
                      AND movement_type = 'allocation' AND status = 'active'
                    """, new { bookingId = e.BookingId, voucherId = pay.VoucherId }, tx,
                    cancellationToken: ct));
            else
                await UnallocatedAdvanceLedger.InsertDepositAsync(connection, tx,
                    e.BranchId, e.CustomerId, pay.VoucherId, pay.Amount,
                    UnallocatedAdvanceLedger.Standalone, userId, ct);
        }
    }
}
