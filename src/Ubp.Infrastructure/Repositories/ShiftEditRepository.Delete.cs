using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class ShiftEditRepository
{
    /// <summary>
    /// حذف سطر من مستندات الشفت (وليس تعديله). القيود:
    /// بند الحجز لا يُحذف إن كان عليه تنفيذ أو حركة كمية (فاتورة/تسوية/تحويل/استهلاك/إذن تسليم)،
    /// وسطور المستندات تُحذف في المسودة فقط، والخدمة المنفذة تُعدّل بعكس + تنفيذ معدّل ولا تُحذف.
    /// السطر يُحذف من المصدر فيختفي تلقائيًا من كل الشاشات والتقارير.
    /// </summary>
    public async Task<ShiftLineDeleteResult> DeleteLineAsync(ShiftLineDeleteInput input,
        Guid userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.EntityType) || input.DocId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // استثناء حارس السند المرحّل داخل معاملة تعديل بيانات الشفت فقط — 0349.
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT set_config('app.shift_edit', 'on', true)", transaction: tx,
            cancellationToken: ct));
        var s = await LoadShiftAsync(connection, input.ShiftId, tx, ct, forUpdate: true);
        // حذف عملية تنفيذ مباشر يعمل بصلاحية مستقلة ولا يشترط شفتًا مفتوحًا.
        if (input.EntityType is not ("booking_execution" or "employee_session") &&
            s.Status != ShiftStatuses.Open && s.ReviewStatus != ShiftReviewStatuses.Pending)
            throw new ValidationAppException("validation.shift_edit_locked");

        var result = input.EntityType switch
        {
            "booking" => await DeleteBookingLineAsync(connection, tx, input, ct),
            "voucher" => await DeleteVoucherLineAsync(connection, tx, input, userId,
                s.Status == ShiftStatuses.Open, ct),
            "operating_expense" => await DeleteExpenseLineAsync(connection, tx, input, ct),
            "commercial_document" => await DeleteCommercialLineAsync(connection, tx, input, ct),
            "service_transfer" => await DeleteTransferLineAsync(connection, tx, input, ct),
            "customer_settlement" => await DeleteSettlementAsync(connection, tx, input, ct),
            "employee_advance" => await DeleteEmployeeAdvanceAsync(connection, tx, input, userId, ct),
            "cash_handover" => await DeleteCashHandoverAsync(connection, tx, input, userId, ct),
            "clearing_settlement" => await DeleteClearingSettlementAsync(connection, tx, input,
                userId, ct),
            "booking_execution" => await DeleteOperationAsync(connection, tx, input,
                userId, ct),
            "employee_session" => await DeleteEmployeeSessionAsync(connection, tx, input, userId, ct),
            _ => throw new ValidationAppException("validation.review_field_not_editable")
        };
        if (result.Deleted)
        {
            await _treasury.RecalculateExternalDoctorAllocationAsync(connection, tx,
                input.ShiftId, userId, ct);
            await RefreshReportSnapshotAsync(connection, tx, input.ShiftId,
                input.EntityType, "حذف", userId, ct);
        }
        await tx.CommitAsync(ct);
        return result;
    }

    /// <summary>رسالة رفض الحذف مع تفصيل الارتباطات المانعة (نوع + عدد/مبلغ).</summary>
    private static ValidationAppException DeleteBlocked(string code,
        IReadOnlyList<string> links) => new(code,
        new Dictionary<string, string> { ["links"] = string.Join(" • ", links) });

    /// <summary>قيد الحذف على بند الحجز: لا تنفيذ ولا حركة كمية ولا مستند يشير للسطر.</summary>
    private static async Task EnsureBookingLineHasNoUsageAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid lineId, decimal delivered, decimal invoiced,
        decimal transferred, decimal settled, CancellationToken ct)
    {
        var links = new List<string>();
        if (delivered > 0) links.Add($"منفَّذ: {delivered:N2}");
        if (invoiced > 0) links.Add($"مفوتر: {invoiced:N2}");
        if (transferred > 0) links.Add($"محوَّل: {transferred:N2}");
        if (settled > 0) links.Add($"مسوّى: {settled:N2}");
        links.AddRange(await LinkedDocumentsAsync(connection, tx, lineId, ct));
        if (links.Count > 0)
            throw DeleteBlocked("validation.shift_delete_line_in_use", links);
    }

    /// <summary>تفصيل المستندات المرتبطة ببند الحجز (نوع + عدد).</summary>
    private static async Task<IReadOnlyList<string>> LinkedDocumentsAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid lineId, CancellationToken ct) =>
        (await connection.QueryAsync<DeleteLinkRow>(new CommandDefinition("""
            SELECT 'تنفيذ' AS Label, count(*)::int AS Count, 0::numeric AS Amount
            FROM booking_execution_lines WHERE booking_line_id = @id
            UNION ALL SELECT 'فاتورة/مستند', count(*)::int, 0::numeric
            FROM commercial_document_lines WHERE booking_line_id = @id
            UNION ALL SELECT 'تسوية حساب', count(*)::int, 0::numeric
            FROM customer_account_settlement_lines WHERE booking_line_id = @id
            UNION ALL SELECT 'إذن تسليم', count(*)::int, 0::numeric
            FROM delivery_note_lines WHERE booking_line_id = @id
            UNION ALL SELECT 'استهلاك خدمة', count(*)::int, 0::numeric
            FROM service_consumptions WHERE booking_line_id = @id
            UNION ALL SELECT 'تحويل خدمات', count(*)::int, 0::numeric
            FROM service_transfer_lines WHERE from_booking_line_id = @id
            """, new { id = lineId }, tx, cancellationToken: ct)))
        .Where(r => r.Count > 0)
        .Select(DeleteLinkRow.ToText)
        .ToList();

    /// <summary>تحرير كمية الحجز من أرصدة المخزون ثم حذف السطر (لا أثر محاسبي على البند).</summary>
    private static async Task DeleteBookingLineCoreAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid lineId, Guid itemId, Guid warehouseId, decimal reservedQty,
        CancellationToken ct)
    {
        // نفس مسار إلغاء الحجز: كمية البند المحجوزة تُرتد إلى رصيد المخزون.
        if (reservedQty > 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE stock_balances
                SET reserved_qty = GREATEST(reserved_qty - @qty, 0), updated_at = now()
                WHERE item_id = @itemId AND warehouse_id = @warehouseId
                """, new { qty = reservedQty, itemId, warehouseId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM booking_lines WHERE id = @id", new { id = lineId }, tx,
            cancellationToken: ct));
    }

    /// <summary>حذف بند حجز: يُشترط ألا يكون على السطر تنفيذ أو حركة كمية.</summary>
    private static async Task<ShiftLineDeleteResult> DeleteBookingLineAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineDeleteInput input,
        CancellationToken ct)
    {
        if (input.LineId is not { } lineId)
            throw new ValidationAppException("validation.required_fields");
        var line = await connection.QuerySingleOrDefaultAsync<BookingLineDeleteRow>(
            new CommandDefinition("""
            SELECT l.booking_id AS BookingId, b.status AS Status, l.reserved_qty AS Reserved,
                   l.delivered_qty AS Delivered, l.invoiced_qty AS Invoiced,
                   l.transferred_qty AS Transferred, l.settled_qty AS Settled,
                   l.item_id AS ItemId, l.warehouse_id AS WarehouseId
            FROM booking_lines l
            JOIN bookings b ON b.id = l.booking_id
            WHERE l.id = @id AND l.booking_id = @doc
            FOR UPDATE OF l, b
            """, new { id = lineId, doc = input.DocId }, tx, cancellationToken: ct));
        if (line is null) throw new NotFoundAppException();
        // القيد الأساسي أولًا: لا حذف لسطر عليه تنفيذ أو حركة كمية.
        await EnsureBookingLineHasNoUsageAsync(connection, tx, lineId, line.Delivered,
            line.Invoiced, line.Transferred, line.Settled, ct);
        if (line.Status is not (BookingStatuses.Draft or BookingStatuses.Confirmed))
            throw new ValidationAppException("validation.shift_edit_locked");

        var remaining = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int FROM booking_lines WHERE booking_id = @doc AND id <> @line
            """, new { doc = input.DocId, line = lineId }, tx, cancellationToken: ct));
        // آخر سطر: الحجز كله يُحذف، فلا بد ألا يكون مرتبطًا بمدفوعات/تسويات/تنفيذ/فواتير.
        if (remaining == 0)
            await EnsureBookingIsEmptyDeletableAsync(connection, tx, input.DocId, ct);

        await DeleteBookingLineCoreAsync(connection, tx, lineId, line.ItemId, line.WarehouseId,
            line.Reserved, ct);

        if (remaining == 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM bookings WHERE id = @id", new { id = input.DocId }, tx,
                cancellationToken: ct));
            return new ShiftLineDeleteResult { Deleted = true, DocumentDeleted = true };
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings SET total_amount = COALESCE(
                (SELECT SUM(total_amount) FROM booking_lines WHERE booking_id = @id), 0)
            WHERE id = @id
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        return new ShiftLineDeleteResult { Deleted = true };
    }

    /// <summary>هل الحجز بلا أي مستند مرتبط يمكن حذفه معه؟ (مدفوعات/تسويات/تنفيذ/فواتير/تحويلات).</summary>
    private static async Task EnsureBookingIsEmptyDeletableAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid bookingId, CancellationToken ct)
    {
        var links = (await connection.QueryAsync<DeleteLinkRow>(new CommandDefinition("""
            SELECT 'مدفوعات' AS Label, count(*)::int AS Count,
                   COALESCE(SUM(amount), 0)::numeric AS Amount
            FROM booking_payments WHERE booking_id = @id
            UNION ALL SELECT 'تنفيذات', count(*)::int, 0::numeric
            FROM booking_executions WHERE booking_id = @id
            UNION ALL SELECT 'تسويات حساب', count(*)::int, 0::numeric
            FROM customer_account_settlements WHERE new_booking_id = @id
            UNION ALL SELECT 'تسويات حساب', count(*)::int, 0::numeric
            FROM customer_account_settlement_lines WHERE booking_id = @id
            UNION ALL SELECT 'تسويات حجز', count(*)::int, 0::numeric
            FROM booking_settlements WHERE booking_id = @id OR target_booking_id = @id
            UNION ALL SELECT 'فواتير/مستندات', count(*)::int, 0::numeric
            FROM commercial_documents WHERE booking_id = @id
            UNION ALL SELECT 'أذون تسليم', count(*)::int, 0::numeric
            FROM delivery_notes WHERE booking_id = @id
            UNION ALL SELECT 'حجوزات مرتبطة', count(*)::int, 0::numeric
            FROM bookings WHERE related_booking_id = @id
            """, new { id = bookingId }, tx, cancellationToken: ct)))
            .Where(r => r.Count > 0)
            .Select(DeleteLinkRow.ToText)
            .ToList();
        if (links.Count > 0)
            throw DeleteBlocked("validation.shift_delete_document_in_use", links);
    }

    /// <summary>سطر بند الحجز المطلوب حذفه (كمياته تحدد قيد «لا تنفيذ على السطر»).</summary>
    private sealed class BookingLineDeleteRow
    {
        public Guid LineId { get; set; }
        public Guid BookingId { get; set; }
        public string Status { get; set; } = "";
        public decimal Reserved { get; set; }
        public decimal Delivered { get; set; }
        public decimal Invoiced { get; set; }
        public decimal Transferred { get; set; }
        public decimal Settled { get; set; }
        public Guid ItemId { get; set; }
        public Guid WarehouseId { get; set; }
    }

    /// <summary>حذف سطر إيصال/سند: المسودة فقط، وبلا ارتباط بتسوية حساب عميل.</summary>
    private async Task<ShiftLineDeleteResult> DeleteVoucherLineAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineDeleteInput input,
        Guid userId, bool shiftOpen, CancellationToken ct)
    {
        if (input.LineId is not { } lineId)
            throw new ValidationAppException("validation.required_fields");
        var doc = await connection.QuerySingleOrDefaultAsync<VoucherDeleteRow>(
            new CommandDefinition("""
            SELECT v.id AS Id, v.status AS Status, v.journal_entry_id AS JournalEntryId,
                   v.treasury_id AS TreasuryId, v.total_amount AS TotalAmount,
                   v.fee_total AS FeeTotal, v.provider_fee_total AS ProviderFeeTotal,
                   v.branch_id AS BranchId, v.voucher_type AS VoucherType,
                   v.shift_id AS ShiftId, v.to_treasury_id AS ToTreasuryId,
                   EXISTS (SELECT 1 FROM customer_account_settlements bs
                           WHERE bs.voucher_id = v.id) AS IsSettlement
            FROM vouchers v WHERE v.id = @id FOR UPDATE
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        if (doc is null) throw new NotFoundAppException();
        await VoucherAllocationCap.EnsureNotInApprovedShiftAsync(connection, tx,
            input.DocId, ct);
        if (doc.Status != "draft")
            throw new ValidationAppException("validation.shift_delete_not_draft");
        if (doc.IsSettlement)
            throw new ValidationAppException("validation.shift_delete_line_in_use");

        var belongs = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int FROM voucher_lines WHERE id = @line AND voucher_id = @doc
            """, new { line = lineId, doc = input.DocId }, tx, cancellationToken: ct));
        if (belongs == 0) throw new NotFoundAppException();
        var remaining = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int FROM voucher_lines WHERE voucher_id = @doc AND id <> @line
            """, new { doc = input.DocId, line = lineId }, tx, cancellationToken: ct));
        if (remaining == 0)
            await EnsureVoucherIsEmptyDeletableAsync(connection, tx, input.DocId, doc.JournalEntryId,
                ct);

        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM voucher_lines WHERE id = @line AND voucher_id = @doc",
            new { line = lineId, doc = input.DocId }, tx, cancellationToken: ct));

        if (remaining == 0)
        {
            await DeleteDraftEntryAsync(connection, tx, doc.JournalEntryId, ct);
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM vouchers WHERE id = @id", new { id = input.DocId }, tx,
                cancellationToken: ct));
            return new ShiftLineDeleteResult { Deleted = true, DocumentDeleted = true };
        }

        // حذف سطر يعيد احتساب العمولتين على السطور الباقية بنسب الخزينة الحالية.
        var recalculated = await RecalculateVoucherFeesAsync(connection, tx, input.DocId,
            doc.TreasuryId,
            new VoucherFeeState(doc.TotalAmount, doc.FeeTotal, doc.ProviderFeeTotal),
            moveToTreasuryMethod: false, ct);
        if (recalculated is null)
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE vouchers SET total_amount = COALESCE(
                    (SELECT SUM(amount) FROM voucher_lines WHERE voucher_id = @id), 0)
                WHERE id = @id
                """, new { id = input.DocId }, tx, cancellationToken: ct));
        if (shiftOpen)
        {
            var current = await connection.QuerySingleAsync<(decimal Total, decimal Fee,
                decimal ProviderFee)>(new CommandDefinition("""
                SELECT total_amount AS Total, fee_total AS Fee,
                       provider_fee_total AS ProviderFee
                FROM vouchers WHERE id = @id
                """, new { id = input.DocId }, tx, cancellationToken: ct));
            decimal Effect(decimal total, decimal fee, decimal providerFee, bool to) =>
                doc.VoucherType switch
                {
                    VoucherTypes.Receipt => total - providerFee,
                    VoucherTypes.Transfer => to ? total : -(total + fee),
                    _ => -total
                };
            await OperatingExpenseRepository.EnsureAvailableAfterEditAsync(
                connection, tx, doc.TreasuryId, doc.BranchId,
                Effect(doc.TotalAmount, doc.FeeTotal, doc.ProviderFeeTotal, false) -
                Effect(current.Total, current.Fee, current.ProviderFee, false), ct);
            if (doc.ToTreasuryId is { } toTreasuryId)
                await OperatingExpenseRepository.EnsureAvailableAfterEditAsync(
                    connection, tx, toTreasuryId, doc.BranchId,
                    Effect(doc.TotalAmount, doc.FeeTotal, doc.ProviderFeeTotal, true) -
                    Effect(current.Total, current.Fee, current.ProviderFee, true), ct);
        }
        await _treasury.RecalculateExternalDoctorAllocationAsync(connection, tx,
            input.ShiftId, userId, ct);
        if (doc.ShiftId is { } voucherShiftId && voucherShiftId != input.ShiftId)
            await _treasury.RecalculateExternalDoctorAllocationAsync(connection, tx,
                voucherShiftId, userId, ct);
        return new ShiftLineDeleteResult { Deleted = true };
    }

    /// <summary>الإيصال بلا سطور: لا يُحذف إن كان مرتبطًا بمدفوعات أو تسويات أو قيد مُرحَّل.</summary>
    private static async Task EnsureVoucherIsEmptyDeletableAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid voucherId, Guid? entryId, CancellationToken ct)
    {
        var links = (await connection.QueryAsync<DeleteLinkRow>(new CommandDefinition("""
            SELECT 'مدفوعات حجز' AS Label, count(*)::int AS Count,
                   COALESCE(SUM(amount), 0)::numeric AS Amount
            FROM booking_payments WHERE voucher_id = @id
            UNION ALL SELECT 'تسويات حجز', count(*)::int, 0::numeric
            FROM booking_settlements WHERE refund_voucher_id = @id
            UNION ALL SELECT 'تسويات حساب', count(*)::int, 0::numeric
            FROM customer_account_settlements WHERE voucher_id = @id
            UNION ALL SELECT 'تخصيصات فواتير', count(*)::int,
                   COALESCE(SUM(amount), 0)::numeric
            FROM document_allocations WHERE source_voucher_id = @id
            """, new { id = voucherId }, tx, cancellationToken: ct)))
            .Where(r => r.Count > 0)
            .Select(DeleteLinkRow.ToText)
            .ToList();
        if (entryId is { } journalId)
        {
            var status = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT status FROM journal_entries WHERE id = @id", new { id = journalId }, tx,
                cancellationToken: ct));
            if (status is not (null or "draft"))
                links.Add($"قيد محاسبي ({status})");
        }
        if (links.Count > 0)
            throw DeleteBlocked("validation.shift_delete_document_in_use", links);
    }

}
