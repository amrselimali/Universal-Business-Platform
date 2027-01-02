using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من ShiftEditRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class ShiftEditRepository
{
    /// <summary>حذف القيد المسودة المرتبط بالإيصال المحذوف (المرحّل لا يُحذف).</summary>
    private static async Task DeleteDraftEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid? entryId, CancellationToken ct)
    {
        if (entryId is not { } journalId) return;
        var status = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT status FROM journal_entries WHERE id = @id FOR UPDATE", new { id = journalId },
            tx, cancellationToken: ct));
        if (status is null or not "draft") return;
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM journal_entry_lines WHERE entry_id = @id", new { id = journalId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM journal_entries WHERE id = @id", new { id = journalId }, tx,
            cancellationToken: ct));
    }

    private sealed class VoucherDeleteRow
    {
        public Guid Id { get; set; }
        public string Status { get; set; } = "";
        public Guid? JournalEntryId { get; set; }
        public bool IsSettlement { get; set; }
        public Guid TreasuryId { get; set; }
        public decimal TotalAmount { get; set; }
        public decimal FeeTotal { get; set; }
        public decimal ProviderFeeTotal { get; set; }
        public Guid BranchId { get; set; }
        public string VoucherType { get; set; } = "";
        public Guid? ShiftId { get; set; }
        public Guid? ToTreasuryId { get; set; }
    }

    /// <summary>حذف سطر مصروف تشغيلي: المسودة فقط (المُرحَّل يُعدّل بقيد فرق).</summary>
    private static async Task<ShiftLineDeleteResult> DeleteExpenseLineAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineDeleteInput input,
        CancellationToken ct)
    {
        if (input.LineId is not { } lineId)
            throw new ValidationAppException("validation.required_fields");
        var doc = await connection.QuerySingleOrDefaultAsync<DocStatusRow>(new CommandDefinition(
            "SELECT id AS Id, status AS Status FROM operating_expenses WHERE id = @id FOR UPDATE",
            new { id = input.DocId }, tx, cancellationToken: ct));
        if (doc is null) throw new NotFoundAppException();
        if (doc.Status != "DRAFT")
            throw new ValidationAppException("validation.shift_delete_not_draft");
        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT 1 FROM operating_expense_payments
                               WHERE expense_id = @id AND status = 'posted')
                """, new { id = input.DocId }, tx, cancellationToken: ct)))
            throw new ValidationAppException("validation.deferred_draft_paid_locked");

        var belongs = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int FROM operating_expense_lines
            WHERE id = @line AND expense_id = @doc
            """, new { line = lineId, doc = input.DocId }, tx, cancellationToken: ct));
        if (belongs == 0) throw new NotFoundAppException();
        var remaining = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int FROM operating_expense_lines
            WHERE expense_id = @doc AND id <> @line
            """, new { doc = input.DocId, line = lineId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM operating_expense_lines WHERE id = @line AND expense_id = @doc
            """, new { line = lineId, doc = input.DocId }, tx, cancellationToken: ct));

        if (remaining == 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM operating_expenses WHERE id = @id", new { id = input.DocId }, tx,
                cancellationToken: ct));
            return new ShiftLineDeleteResult { Deleted = true, DocumentDeleted = true };
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE operating_expenses SET total_amount = COALESCE(
                (SELECT SUM(amount) FROM operating_expense_lines WHERE expense_id = @id), 0)
            WHERE id = @id
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        return new ShiftLineDeleteResult { Deleted = true };
    }

    /// <summary>حذف سطر مستند تجاري (فاتورة/مرتجع) مسودة.</summary>
    private static async Task<ShiftLineDeleteResult> DeleteCommercialLineAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineDeleteInput input,
        CancellationToken ct)
    {
        if (input.LineId is not { } lineId)
            throw new ValidationAppException("validation.required_fields");
        var doc = await connection.QuerySingleOrDefaultAsync<DocStatusRow>(new CommandDefinition("""
            SELECT id AS Id, status AS Status FROM commercial_documents WHERE id = @id FOR UPDATE
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        if (doc is null) throw new NotFoundAppException();
        if (doc.Status != "draft")
            throw new ValidationAppException("validation.shift_delete_not_draft");

        var belongs = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int FROM commercial_document_lines
            WHERE id = @line AND document_id = @doc
            """, new { line = lineId, doc = input.DocId }, tx, cancellationToken: ct));
        if (belongs == 0) throw new NotFoundAppException();
        // السطر مرتبط بمرتجع بيع/شراء: لا يُحذف.
        var returnLinks = (await connection.QueryAsync<DeleteLinkRow>(new CommandDefinition("""
            SELECT 'مرتجع بيع' AS Label, count(*)::int AS Count, 0::numeric AS Amount
            FROM sales_return_links WHERE original_line_id = @line
            UNION ALL SELECT 'مرتجع شراء', count(*)::int, 0::numeric
            FROM commercial_return_links WHERE original_line_id = @line
            """, new { line = lineId }, tx, cancellationToken: ct)))
            .Where(r => r.Count > 0)
            .Select(DeleteLinkRow.ToText)
            .ToList();
        if (returnLinks.Count > 0)
            throw DeleteBlocked("validation.shift_delete_line_in_use", returnLinks);

        var remaining = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int FROM commercial_document_lines
            WHERE document_id = @doc AND id <> @line
            """, new { doc = input.DocId, line = lineId }, tx, cancellationToken: ct));
        if (remaining == 0)
            await EnsureCommercialIsEmptyDeletableAsync(connection, tx, input.DocId, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM commercial_document_lines WHERE id = @line AND document_id = @doc
            """, new { line = lineId, doc = input.DocId }, tx, cancellationToken: ct));

        if (remaining == 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM commercial_documents WHERE id = @id", new { id = input.DocId }, tx,
                cancellationToken: ct));
            return new ShiftLineDeleteResult { Deleted = true, DocumentDeleted = true };
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE commercial_documents SET total = COALESCE(
                (SELECT SUM(total_amount) FROM commercial_document_lines
                 WHERE document_id = @id), 0)
            WHERE id = @id
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        return new ShiftLineDeleteResult { Deleted = true };
    }

    /// <summary>المستند التجاري بلا سطور: لا يُحذف إن كان مرتبطًا بأذون تسليم/تخصيصات/مستند أصل.</summary>
    private static async Task EnsureCommercialIsEmptyDeletableAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid documentId, CancellationToken ct)
    {
        var links = (await connection.QueryAsync<DeleteLinkRow>(new CommandDefinition("""
            SELECT 'أذون تسليم' AS Label, count(*)::int AS Count, 0::numeric AS Amount
            FROM delivery_notes WHERE invoice_id = @id
            UNION ALL SELECT 'تخصيصات مستندات', count(*)::int, 0::numeric
            FROM document_allocations WHERE target_document_id = @id
            UNION ALL SELECT 'مستندات مرتبطة', count(*)::int, 0::numeric
            FROM commercial_documents WHERE original_document_id = @id
            """, new { id = documentId }, tx, cancellationToken: ct)))
            .Where(r => r.Count > 0)
            .Select(DeleteLinkRow.ToText)
            .ToList();
        if (links.Count > 0)
            throw DeleteBlocked("validation.shift_delete_document_in_use", links);
    }

    /// <summary>
    /// حذف تسوية حساب عميل (مسودة): يرجّع الكميات المسوّاة إلى بنود الحجز، ويحذف إيصال
    /// التسوية وقيده المسودة، ويحذف حجز العرض الجديد الناتج عنها إن لم يُستخدم.
    /// </summary>
    private static async Task<ShiftLineDeleteResult> DeleteSettlementAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineDeleteInput input,
        CancellationToken ct)
    {
        var s = await connection.QuerySingleOrDefaultAsync<SettlementDeleteRow>(
            new CommandDefinition("""
            SELECT s.id AS Id, s.voucher_id AS VoucherId, s.new_booking_id AS NewBookingId,
                   s.journal_entry_id AS JournalEntryId, s.status AS Status,
                   v.status AS VoucherStatus
            FROM customer_account_settlements s
            LEFT JOIN vouchers v ON v.id = s.voucher_id
            WHERE s.id = @id FOR UPDATE OF s
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        if (s is null) throw new NotFoundAppException();
        // التسوية المُرحَّلة لها قيود/إيصالات مُرحَّلة: تُعكس محاسبيًا ولا تُحذف.
        var links = new List<string>();
        if (s.Status != "draft") links.Add($"حالة التسوية: {s.Status}");
        if (s.VoucherStatus is not null and not "draft")
            links.Add($"إيصال التسوية: {s.VoucherStatus}");
        if (links.Count > 0)
            throw DeleteBlocked("validation.shift_delete_settlement_posted", links);

        // فصل مراجع التسوية عن مستنداتها أولًا (الإيصال والحجز الجديد) حتى تُحذف بلا قيود FK.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_account_settlements SET new_booking_id = NULL, voucher_id = NULL
            WHERE id = @id
            """, new { id = s.Id }, tx, cancellationToken: ct));

        // حجز العرض الجديد: يُحذف مع التسوية فقط إن لم تكن عليه مدفوعات/تنفيذ/فواتير.
        if (s.NewBookingId is { } newBooking)
        {
            await EnsureBookingIsEmptyDeletableAsync(connection, tx, newBooking, ct);
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE stock_balances sb
                SET reserved_qty = GREATEST(sb.reserved_qty - l.reserved_qty, 0), updated_at = now()
                FROM booking_lines l
                WHERE l.booking_id = @id AND l.reserved_qty > 0
                  AND sb.item_id = l.item_id AND sb.warehouse_id = l.warehouse_id
                """, new { id = newBooking }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM bookings WHERE id = @id", new { id = newBooking }, tx,
                cancellationToken: ct));
        }

        // إرجاع الكميات المسوّاة إلى بنود الحجز (عكس أثر التسوية تمامًا).
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_lines l
            SET reserved_qty = l.reserved_qty + x.qty,
                settled_qty = GREATEST(l.settled_qty - x.qty, 0)
            FROM (SELECT booking_line_id, SUM(settled_qty) AS qty
                  FROM customer_account_settlement_lines WHERE settlement_id = @id
                  GROUP BY booking_line_id) x
            WHERE l.id = x.booking_line_id
            """, new { id = s.Id }, tx, cancellationToken: ct));
        // إعادة حجز المخزون الذي حرّرته التسوية للبضاعة — 0373.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE stock_balances sb
            SET reserved_qty = sb.reserved_qty + x.qty, updated_at = now()
            FROM (SELECT l.item_id, bl.warehouse_id, SUM(l.settled_qty) AS qty
                  FROM customer_account_settlement_lines l
                  JOIN booking_lines bl ON bl.id = l.booking_line_id
                  JOIN items i ON i.id = l.item_id AND i.item_type = 'GOODS'
                  WHERE l.settlement_id = @id
                  GROUP BY l.item_id, bl.warehouse_id) x
            WHERE sb.item_id = x.item_id AND sb.warehouse_id = x.warehouse_id
            """, new { id = s.Id }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings b
            SET settled_amount = GREATEST(b.settled_amount - x.amount, 0)
            FROM (SELECT booking_id, SUM(settled_qty * booked_unit_price) AS amount
                  FROM customer_account_settlement_lines WHERE settlement_id = @id
                  GROUP BY booking_id) x
            WHERE b.id = x.booking_id
            """, new { id = s.Id }, tx, cancellationToken: ct));

        // سجلات تعديل الحجز الخاصة بهذه التسوية تُحذف معها.
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM reservation_adjustments a
            USING customer_account_settlement_lines l
            WHERE l.settlement_id = @id AND a.booking_line_id = l.booking_line_id
              AND a.kind = 'SETTLEMENT'
              AND (a.voucher_id IS NULL OR a.voucher_id = @voucher)
            """, new { id = s.Id, voucher = s.VoucherId }, tx, cancellationToken: ct));

        // إيصال التسوية وقيده (المسودة فقط — المُرحّل مُنِع أعلاه).
        if (s.VoucherId is { } voucherId)
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM vouchers WHERE id = @id AND status = 'draft'",
                new { id = voucherId }, tx, cancellationToken: ct));
        await DeleteDraftEntryAsync(connection, tx, s.JournalEntryId, ct);

        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM customer_account_settlements WHERE id = @id", new { id = s.Id }, tx,
            cancellationToken: ct));
        return new ShiftLineDeleteResult { Deleted = true, DocumentDeleted = true };
    }

    private sealed class SettlementDeleteRow
    {
        public Guid Id { get; set; }
        public Guid? VoucherId { get; set; }
        public Guid? NewBookingId { get; set; }
        public Guid? JournalEntryId { get; set; }
        public string Status { get; set; } = "";
        public string? VoucherStatus { get; set; }
    }

    /// <summary>سطر مرتبط بعدد من المستندات: يُعرض النوع والعدد في رسالة الرفض.</summary>
    private sealed class DeleteLinkRow
    {
        public string Label { get; set; } = "";
        public int Count { get; set; }
        public decimal Amount { get; set; }

        public static string ToText(DeleteLinkRow row) => row.Amount > 0
            ? $"{row.Label}: {row.Count} (بمبلغ {row.Amount:N2})"
            : $"{row.Label}: {row.Count}";
    }

    private sealed class DocStatusRow
    {
        public Guid Id { get; set; }
        public string Status { get; set; } = "";
    }

}
