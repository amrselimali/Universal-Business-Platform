using System.Globalization;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من ReviewAdjustmentRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class ReviewAdjustmentRepository
{
    private static async Task<Guid?> ApplyBookingAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid adjId, Guid? lineId, string field, string? newValue,
        Guid userId, CancellationToken ct)
    {
        if (lineId is null) return null;
        var line = await connection.QuerySingleOrDefaultAsync<(Guid BookingId, Guid BranchId,
            string? DocNo, Guid CustomerId, decimal Quantity, decimal UnitPrice,
            decimal DiscountPercent, Guid? TaxId, decimal TotalAmount)>(
            new CommandDefinition("""
            SELECT l.booking_id AS BookingId, b.branch_id AS BranchId, b.doc_no AS DocNo,
                   b.customer_id AS CustomerId, l.quantity AS Quantity, l.unit_price AS UnitPrice,
                   l.discount_percent AS DiscountPercent, l.tax_id AS TaxId,
                   l.total_amount AS TotalAmount
            FROM booking_lines l JOIN bookings b ON b.id = l.booking_id
            WHERE l.id = @id FOR UPDATE OF l
            """, new { id = lineId }, tx, cancellationToken: ct));
        if (line.BookingId == Guid.Empty) return null;

        var qty = field == ReviewAdjustmentRules.Quantity ? ParseDec(newValue) : line.Quantity;
        var price = field == ReviewAdjustmentRules.UnitPrice ? ParseDec(newValue) : line.UnitPrice;
        if (qty <= 0) qty = line.Quantity;

        var gross = qty * price;
        var discount = Math.Round(gross * line.DiscountPercent / 100m, 2,
            MidpointRounding.AwayFromZero);
        var net = Math.Round(gross - discount, 2, MidpointRounding.AwayFromZero);
        var rate = line.TaxId is null ? 0m : await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition("SELECT COALESCE(rate,0) FROM taxes WHERE id = @id",
                new { id = line.TaxId }, tx, cancellationToken: ct));
        var tax = Math.Round(net * rate / 100m, 2, MidpointRounding.AwayFromZero);
        var total = Math.Round(net + tax, 2, MidpointRounding.AwayFromZero);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_lines
            SET quantity = @qty, unit_price = @price, net_amount = @net, tax_amount = @tax,
                total_amount = @total, reserved_qty = GREATEST(reserved_qty + (@qty - @oldQty), 0)
            WHERE id = @id
            """, new { qty, price, net, tax, total, oldQty = line.Quantity, id = lineId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings SET total_amount = COALESCE(
                (SELECT SUM(total_amount) FROM booking_lines WHERE booking_id = @bookingId), 0)
            WHERE id = @bookingId
            """, new { bookingId = line.BookingId }, tx, cancellationToken: ct));

        var delta = total - line.TotalAmount;
        if (delta == 0) return null;
        var receivable = await NeedAsync(connection, tx, PostingKeys.CustomerReceivable, ct);
        var revenue = await NeedAsync(connection, tx, PostingKeys.SalesRevenue, ct);
        var docNo = line.DocNo ?? adjId.ToString("N")[..8];
        return delta > 0
            ? await PostDiffAsync(connection, tx, line.BranchId, DateTime.UtcNow.Date, docNo,
                $"فرق تعديل مراجعة حجز {docNo}", receivable, revenue, delta, line.CustomerId,
                null, adjId, userId, ct)
            : await PostDiffAsync(connection, tx, line.BranchId, DateTime.UtcNow.Date, docNo,
                $"فرق تعديل مراجعة حجز {docNo}", revenue, receivable, -delta, line.CustomerId,
                null, adjId, userId, ct);
    }

    private static async Task<Guid?> ApplyExpenseAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid adjId, Guid? lineId, string field, string? newValue,
        Guid userId, CancellationToken ct)
    {
        if (lineId is null) return null;
        var line = await connection.QuerySingleOrDefaultAsync<(Guid ExpenseId, Guid BranchId,
            string? DocNo, Guid AccountId, decimal Quantity, decimal UnitPrice, decimal Amount,
            Guid? TreasuryId, Guid? SupplierId)>(new CommandDefinition("""
            SELECT o.id AS ExpenseId, o.branch_id AS BranchId, o.doc_no AS DocNo,
                   l.account_id AS AccountId, l.quantity AS Quantity, l.unit_price AS UnitPrice,
                   l.amount AS Amount, o.treasury_id AS TreasuryId, o.supplier_id AS SupplierId
            FROM operating_expense_lines l JOIN operating_expenses o ON o.id = l.expense_id
            WHERE l.id = @id FOR UPDATE OF l
            """, new { id = lineId }, tx, cancellationToken: ct));
        if (line.ExpenseId == Guid.Empty) return null;

        if (field == ReviewAdjustmentRules.Description)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE operating_expense_lines SET description = @v WHERE id = @id",
                new { v = newValue, id = lineId }, tx, cancellationToken: ct));
            return null;
        }

        var qty = field == ReviewAdjustmentRules.Quantity ? ParseDec(newValue) : line.Quantity;
        var price = field == ReviewAdjustmentRules.UnitPrice ? ParseDec(newValue) : line.UnitPrice;
        if (qty <= 0) qty = line.Quantity;
        var amount = field == ReviewAdjustmentRules.Amount
            ? ParseDec(newValue)
            : Math.Round(qty * price, 2, MidpointRounding.AwayFromZero);
        if (amount < 0) amount = 0;

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE operating_expense_lines
            SET quantity = @qty, unit_price = @price, amount = @amount WHERE id = @id
            """, new { qty, price, amount, id = lineId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE operating_expenses SET total_amount = COALESCE(
                (SELECT SUM(amount) FROM operating_expense_lines WHERE expense_id = @expenseId), 0)
            WHERE id = @expenseId
            """, new { expenseId = line.ExpenseId }, tx, cancellationToken: ct));

        var delta = amount - line.Amount;
        if (delta == 0) return null;
        Guid credit;
        Guid? supplierId = null;
        if (line.TreasuryId is { } tid)
            credit = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
                "SELECT account_id FROM treasuries WHERE id = @id", new { id = tid }, tx,
                cancellationToken: ct));
        else
        {
            credit = await NeedAsync(connection, tx, PostingKeys.SupplierPayable, ct);
            supplierId = line.SupplierId;
        }
        var docNo = line.DocNo ?? adjId.ToString("N")[..8];
        return delta > 0
            ? await PostDiffAsync(connection, tx, line.BranchId, DateTime.UtcNow.Date, docNo,
                $"فرق تعديل مراجعة مصروف {docNo}", line.AccountId, credit, delta, null,
                supplierId, adjId, userId, ct)
            : await PostDiffAsync(connection, tx, line.BranchId, DateTime.UtcNow.Date, docNo,
                $"فرق تعديل مراجعة مصروف {docNo}", credit, line.AccountId, -delta, null,
                supplierId, adjId, userId, ct);
    }

    private static async Task<Guid?> ApplyVoucherAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid? lineId, string field, string? newValue, Guid userId,
        CancellationToken ct)
    {
        if (lineId is null || field != ReviewAdjustmentRules.Amount) return null;
        var line = await connection.QuerySingleOrDefaultAsync<(Guid VoucherId, Guid BranchId,
            string? DocNo, string VoucherType, string? PartyType, Guid? PartyId, Guid TreasuryId,
            decimal Amount)>(new CommandDefinition("""
            SELECT v.id AS VoucherId, v.branch_id AS BranchId, v.doc_no AS DocNo,
                   v.voucher_type AS VoucherType, v.party_type::text AS PartyType,
                   v.party_id AS PartyId, v.treasury_id AS TreasuryId, l.amount AS Amount
            FROM voucher_lines l JOIN vouchers v ON v.id = l.voucher_id
            WHERE l.id = @id FOR UPDATE OF l
            """, new { id = lineId }, tx, cancellationToken: ct));
        if (line.VoucherId == Guid.Empty) return null;

        var amount = ParseDec(newValue);
        if (amount <= 0) return null;
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE voucher_lines SET amount = @amount WHERE id = @id",
            new { amount, id = lineId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE vouchers SET total_amount = COALESCE(
                (SELECT SUM(amount) FROM voucher_lines WHERE voucher_id = @voucherId), 0)
            WHERE id = @voucherId
            """, new { voucherId = line.VoucherId }, tx, cancellationToken: ct));

        var delta = amount - line.Amount;
        if (delta == 0) return null;
        var treasury = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
            "SELECT account_id FROM treasuries WHERE id = @id", new { id = line.TreasuryId }, tx,
            cancellationToken: ct));
        var isReceipt = line.VoucherType == VoucherTypes.Receipt;
        var advance = isReceipt
            ? await NeedAsync(connection, tx, PostingKeys.CustomerAdvances, ct)
            : await NeedAsync(connection, tx, PostingKeys.SupplierAdvances, ct);
        Guid? customerId = isReceipt && line.PartyType == "C" ? line.PartyId : null;
        Guid? supplierId = !isReceipt && line.PartyType == "S" ? line.PartyId : null;
        var docNo = line.DocNo ?? line.VoucherId.ToString("N")[..8];

        var (debit, credit) = isReceipt ? (treasury, advance) : (advance, treasury);
        return delta > 0
            ? await PostDiffAsync(connection, tx, line.BranchId, DateTime.UtcNow.Date, docNo,
                $"فرق تعديل مراجعة سند {docNo}", debit, credit, delta, customerId, supplierId,
                line.VoucherId, userId, ct)
            : await PostDiffAsync(connection, tx, line.BranchId, DateTime.UtcNow.Date, docNo,
                $"فرق تعديل مراجعة سند {docNo}", credit, debit, -delta, customerId, supplierId,
                line.VoucherId, userId, ct);
    }

    /// <summary>تعديل كمية تحويل خدمات عند المراجعة قبل الترحيل — يعدّل الكميات المنقولة بالفرق — 0085.</summary>
    private static async Task<Guid?> ApplyServiceTransferAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid? lineId, string field, string? newValue, Guid userId,
        CancellationToken ct)
    {
        if (lineId is null || field != ReviewAdjustmentRules.Quantity) return null;
        var newQty = ParseDec(newValue);
        if (newQty <= 0) return null;

        var tl = await connection.QuerySingleOrDefaultAsync<(Guid TransferId, int LineNo,
            Guid FromBookingLineId, decimal UnitPrice, decimal Quantity)>(new CommandDefinition("""
            SELECT transfer_id AS TransferId, line_no AS LineNo,
                   from_booking_line_id AS FromBookingLineId, unit_price AS UnitPrice,
                   quantity AS Quantity
            FROM service_transfer_lines WHERE id = @id FOR UPDATE
            """, new { id = lineId }, tx, cancellationToken: ct));
        if (tl.TransferId == Guid.Empty) return null;

        var delta = newQty - tl.Quantity;
        if (delta == 0) return null;

        // بند العميل المحوَّل إليه (داخل حجز التحويل) — لا يُسمح بالتعديل بعد بدء تنفيذه.
        var targetBookingId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT target_booking_id FROM service_transfers WHERE id = @t",
            new { t = tl.TransferId }, tx, cancellationToken: ct));
        Guid? targetLineId = null;
        if (targetBookingId is { } tb)
        {
            targetLineId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                "SELECT id FROM booking_lines WHERE booking_id = @b AND line_no = @lineNo",
                new { b = tb, lineNo = tl.LineNo }, tx, cancellationToken: ct));
            if (targetLineId is { } targetLine)
            {
                var delivered = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition(
                    "SELECT delivered_qty FROM booking_lines WHERE id = @id", new { id = targetLine },
                    tx, cancellationToken: ct));
                if (delivered > 0)
                    throw new ValidationAppException("validation.transfer_edit_locked");
            }
        }

        // تعديل الكمية في المصدر بالفرق (خصم عند الزيادة، إرجاع عند النقصان).
        if (delta > 0)
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE booking_lines
                SET reserved_qty = reserved_qty - @delta, transferred_qty = transferred_qty + @delta
                WHERE id = @id AND reserved_qty >= @delta
                """, new { delta, id = tl.FromBookingLineId }, tx, cancellationToken: ct));
            if (affected == 0)
                throw new ValidationAppException("validation.transfer_quantity_exceeds");
        }
        else
        {
            var inc = -delta;
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE booking_lines
                SET reserved_qty = reserved_qty + @inc, transferred_qty = transferred_qty - @inc
                WHERE id = @id
                """, new { inc, id = tl.FromBookingLineId }, tx, cancellationToken: ct));
        }

        var amount = Math.Round(newQty * tl.UnitPrice, 2, MidpointRounding.AwayFromZero);
        // ضبط بند العميل المحوَّل إليه: الكمية/المحجوز = الجديدة، والتحويل = سالبها.
        if (targetLineId is { } target)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE booking_lines
                SET quantity = @qty, reserved_qty = @qty, transferred_qty = -@qty,
                    net_amount = @amount, total_amount = @amount
                WHERE id = @id
                """, new { qty = newQty, amount, id = target }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE bookings SET total_amount = COALESCE(
                    (SELECT SUM(total_amount) FROM booking_lines WHERE booking_id = @b), 0)
                WHERE id = @b
                """, new { b = targetBookingId }, tx, cancellationToken: ct));
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE service_transfer_lines SET quantity = @qty, amount = @amount WHERE id = @id",
            new { qty = newQty, amount, id = lineId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE service_transfers
            SET total_quantity = COALESCE(
                    (SELECT SUM(quantity) FROM service_transfer_lines WHERE transfer_id = @t), 0),
                total_amount = COALESCE(
                    (SELECT SUM(amount) FROM service_transfer_lines WHERE transfer_id = @t), 0)
            WHERE id = @t AND status = 'draft'
            """, new { t = tl.TransferId }, tx, cancellationToken: ct));
        return null;
    }
}
