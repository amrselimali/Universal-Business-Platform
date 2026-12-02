using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تصحيح سعر بند خدمة محجوزة **بعد** التثبيت/اعتماد المراجعة — 0237.
/// لا يعتمد على الشفت: يُرحّل قيد تسوية مستقلًا بالفرق على حساب العميل مقابل الإيراد،
/// حتى لو كانت الخدمة في شفت مقفول أو مُرجعة.
/// </summary>
public sealed partial class BookingRepository
{
    public async Task<BookingPriceAdjustment> AdjustLinePriceAsync(
        BookingPriceAdjustmentInput input, Guid userId, CancellationToken ct = default)
    {
        if (input.LineId == Guid.Empty || input.BookingId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.NewUnitPrice < 0)
            throw new ValidationAppException("validation.booking_price_invalid");
        if (string.IsNullOrWhiteSpace(input.Reason))
            throw new ValidationAppException("validation.booking_price_reason_required");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var line = await connection.QuerySingleOrDefaultAsync<(Guid LineId, Guid BookingId,
            Guid BranchId, Guid? CustomerId, string Status, string? DocNo, decimal Quantity,
            decimal UnitPrice, decimal DiscountPercent, Guid? TaxId, decimal TotalAmount)>(
            new CommandDefinition("""
                SELECT l.id AS LineId, l.booking_id AS BookingId, b.branch_id AS BranchId,
                       b.customer_id AS CustomerId, b.status AS Status, b.doc_no AS DocNo,
                       l.quantity AS Quantity, l.unit_price AS UnitPrice,
                       l.discount_percent AS DiscountPercent, l.tax_id AS TaxId,
                       l.total_amount AS TotalAmount
                FROM booking_lines l JOIN bookings b ON b.id = l.booking_id
                WHERE l.id = @id AND l.booking_id = @bookingId
                FOR UPDATE OF l
                """, new { id = input.LineId, bookingId = input.BookingId }, tx,
                cancellationToken: ct));
        if (line.LineId == Guid.Empty)
            throw new ValidationAppException("validation.booking_line_not_found");
        if (string.Equals(line.Status, BookingStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            throw new ValidationAppException("validation.booking_cancelled");

        var gross = Round(line.Quantity * input.NewUnitPrice);
        var discount = Round(gross * line.DiscountPercent / 100m);
        var net = Round(gross - discount);
        var rate = line.TaxId is null
            ? 0m
            : await connection.ExecuteScalarAsync<decimal>(new CommandDefinition(
                "SELECT COALESCE(rate, 0) FROM taxes WHERE id = @id",
                new { id = line.TaxId }, tx, cancellationToken: ct));
        var tax = Round(net * rate / 100m);
        var total = Round(net + tax);
        var delta = Round(total - line.TotalAmount);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_lines
            SET unit_price = @price, net_amount = @net, tax_amount = @tax, total_amount = @total
            WHERE id = @id
            """, new { price = input.NewUnitPrice, net, tax, total, id = line.LineId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings
            SET total_amount = COALESCE(
                (SELECT SUM(total_amount) FROM booking_lines WHERE booking_id = @bookingId), 0)
            WHERE id = @bookingId
            """, new { bookingId = line.BookingId }, tx, cancellationToken: ct));

        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('BOOKING_PRICE_ADJ'::varchar, @branchId::uuid,
                                        @date::date, 'BPA'::varchar, 6::smallint)
            """, new { branchId = line.BranchId, date = input.AdjustedAt.Date }, tx,
            cancellationToken: ct));

        var adjustmentId = Guid.CreateVersion7();
        Guid? entryId = null;
        if (delta != 0)
            entryId = await PostDifferenceAsync(connection, tx, adjustmentId, line.BranchId,
                input.AdjustedAt.Date, docNo, line.CustomerId, delta, userId, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO booking_price_adjustments
                (id, doc_no, booking_id, line_id, branch_id, customer_id, adjusted_at,
                 old_unit_price, new_unit_price, old_total, new_total, diff_amount, reason,
                 journal_entry_id, created_by)
            VALUES (@id, @docNo, @bookingId, @lineId, @branchId, @customerId, @adjustedAt,
                    @oldPrice, @newPrice, @oldTotal, @newTotal, @diffAmount, @reason,
                    @entryId::uuid, @userId)
            """, new { id = adjustmentId, docNo, bookingId = line.BookingId, lineId = line.LineId,
                branchId = line.BranchId, customerId = line.CustomerId,
                adjustedAt = input.AdjustedAt.Date, oldPrice = line.UnitPrice,
                newPrice = input.NewUnitPrice, oldTotal = line.TotalAmount, newTotal = total,
                diffAmount = delta, reason = input.Reason.Trim(), entryId, userId }, tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);

        return new BookingPriceAdjustment
        {
            Id = adjustmentId, DocNo = docNo, BookingId = line.BookingId, LineId = line.LineId,
            BranchId = line.BranchId, CustomerId = line.CustomerId,
            AdjustedAt = input.AdjustedAt.Date, OldUnitPrice = line.UnitPrice,
            NewUnitPrice = input.NewUnitPrice, OldTotal = line.TotalAmount, NewTotal = total,
            DiffAmount = delta, Reason = input.Reason.Trim(), JournalEntryId = entryId
        };
    }

    /// <summary>قيد تسوية مستقل بالفرق: زيادة ⇒ مدين العميل/دائن الإيراد، تخفيض ⇒ العكس.</summary>
    private static async Task<Guid?> PostDifferenceAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid adjustmentId, Guid branchId, DateTime date, string docNo,
        Guid? customerId, decimal delta, Guid userId, CancellationToken ct)
    {
        var receivable = await ResolveAccountAsync(connection, tx, PostingKeys.CustomerReceivable,
            ct);
        var revenue = await ResolveAccountAsync(connection, tx, PostingKeys.SalesRevenue, ct);
        if (receivable == revenue) return null;

        var debit = delta > 0 ? receivable : revenue;
        var credit = delta > 0 ? revenue : receivable;
        var amount = Math.Abs(delta);
        var description = $"فرق تصحيح سعر بند حجز {docNo}";
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'sales' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var entryId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    'booking_price_adjustment', @sourceId, @amount, @amount, @userId)
            """, new { entryId, journalId, branchId, date = date.Date, docNo, description, amount,
                sourceId = adjustmentId, userId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, customer_id,
                 branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @debit, @description, @amount, 0, @customerId,
                    @branchId, @date),
                   (@id2, @entryId, 2, @credit, @description, 0, @amount, NULL, @branchId, @date)
            """, new { id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId, debit,
                credit, description, amount, customerId, branchId, date = date.Date }, tx,
            cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        return entryId;
    }

    private static async Task<Guid> ResolveAccountAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string key, CancellationToken ct)
    {
        var accountId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM posting_defaults WHERE setting_key = @key",
            new { key }, tx, cancellationToken: ct));
        return accountId ?? throw new ValidationAppException("validation.posting_account_missing",
            new Dictionary<string, string> { ["key"] = key, ["module"] = "sales" });
    }

    private static decimal Round(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
