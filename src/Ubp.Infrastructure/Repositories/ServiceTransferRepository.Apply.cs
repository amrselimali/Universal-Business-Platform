using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>تطبيق كمية تحويل الخدمات وتخصيص رصيده المدفوع عند المسودة — 0315.</summary>
public sealed partial class ServiceTransferRepository
{
    private sealed class ApplyLine
    {
        public Guid Id { get; set; }
        public int LineNo { get; set; }
        public Guid FromBookingLineId { get; set; }
        public Guid SourceBookingId { get; set; }
        public string? SourceBookingNo { get; set; }
        public string SourceBookingStatus { get; set; } = "";
        public string SourceBookingSource { get; set; } = "";
        public Guid ItemId { get; set; }
        public Guid UnitId { get; set; }
        public Guid WarehouseId { get; set; }
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal Amount { get; set; }
        public decimal NetAmount { get; set; }
        public decimal TaxAmount { get; set; }
        public decimal PaidAmount { get; set; }
        public decimal CashPaidAmount { get; set; }
        public decimal SourceQuantity { get; set; }
        public decimal SourceNet { get; set; }
        public decimal SourceTax { get; set; }
        public decimal SourceTotal { get; set; }
        public decimal DiscountPercent { get; set; }
        public Guid? TaxId { get; set; }
        public string OperationType { get; set; } = ServiceOperationTypes.Normal;
        public Guid? EmployeeId { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
    }

    /// <summary>
    /// نقل الكمية والرصيد المدفوع فعلياً عند إنشاء المسودة حتى تظهر المستلمة
    /// مسددة وقابلة للتنفيذ قبل الترحيل. idempotent عبر target_booking_id.
    /// مسودة قديمة بلا حجز مستهدف تُتحقق من رصيدها المدفوع هنا قبل التطبيق.
    /// </summary>
    public static async Task<Guid> ApplyQuantitiesCoreAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid transferId, Guid userId, CancellationToken ct = default)
    {
        var head = await connection.QuerySingleOrDefaultAsync<(Guid Id, Guid BranchId,
            string? DocNo, DateTime DocDate, Guid ToCustomerId, string Status,
            Guid? TargetBookingId)>(new CommandDefinition("""
            SELECT id AS Id, branch_id AS BranchId, doc_no AS DocNo, doc_date AS DocDate,
                   to_customer_id AS ToCustomerId, status AS Status,
                   target_booking_id AS TargetBookingId
            FROM service_transfers WHERE id = @transferId FOR UPDATE
            """, new { transferId }, tx, cancellationToken: ct));
        if (head.Id == Guid.Empty) throw new NotFoundAppException();
        if (head.Status != ServiceTransferStatuses.Draft)
            throw new ValidationAppException("validation.transfer_not_draft");
        if (head.TargetBookingId is { } existing) return existing;

        var lines = (await connection.QueryAsync<ApplyLine>(new CommandDefinition("""
            SELECT l.id AS Id, l.line_no AS LineNo,
                   l.from_booking_line_id AS FromBookingLineId,
                   b.id AS SourceBookingId, b.doc_no AS SourceBookingNo,
                   b.status AS SourceBookingStatus, b.source AS SourceBookingSource,
                   l.item_id AS ItemId, l.unit_id AS UnitId,
                   l.warehouse_id AS WarehouseId, l.quantity AS Quantity,
                   l.unit_price AS UnitPrice, l.amount AS Amount,
                   l.net_amount AS NetAmount, l.tax_amount AS TaxAmount,
                   l.paid_amount AS PaidAmount, l.cash_paid_amount AS CashPaidAmount,
                   bl.quantity AS SourceQuantity, bl.net_amount AS SourceNet,
                   bl.tax_amount AS SourceTax, bl.total_amount AS SourceTotal,
                   bl.discount_percent AS DiscountPercent, bl.tax_id AS TaxId,
                   bl.operation_type AS OperationType, bl.employee_id AS EmployeeId,
                   b.expires_at AS ExpiresAt
            FROM service_transfer_lines l
            JOIN booking_lines bl ON bl.id = l.from_booking_line_id
            JOIN bookings b ON b.id = bl.booking_id
            WHERE l.transfer_id = @transferId ORDER BY l.line_no
            """, new { transferId }, tx, cancellationToken: ct))).ToList();
        if (lines.Count == 0)
            throw new ValidationAppException("validation.document_has_no_lines");
        if (lines.Any(l => l.SourceBookingSource == BookingSources.Appointment ||
                           l.SourceBookingStatus is "draft" or "cancelled" or "reversed"))
            throw new ValidationAppException("validation.transfer_source_not_found");

        // مسودة قديمة (قبل 0315): paid_amount صفر رغم قيمة موجبة — نعيد حساب
        // القيمة بنسبة المصدر ونتحقق من الرصيد المدفوع قبل نقل أي كمية.
        foreach (var group in lines.GroupBy(l => l.SourceBookingId))
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT id FROM bookings WHERE id = @id FOR UPDATE",
                new { id = group.Key }, tx, cancellationToken: ct));
            if (!group.Any(l => l.Amount > 0 && l.PaidAmount == 0)) continue;
            var available = await AvailablePaidAsync(connection, tx, group.Key, ct);
            var cashLeft = available.Cash;
            var requested = 0m;
            foreach (var line in group)
            {
                var v = ProportionalValue(line.Quantity, line.SourceQuantity,
                    line.SourceTotal, line.SourceNet, line.SourceTax);
                line.Amount = v.Value; line.NetAmount = v.Net; line.TaxAmount = v.Tax;
                line.PaidAmount = v.Value;
                line.CashPaidAmount = Math.Min(v.Value, cashLeft);
                cashLeft -= line.CashPaidAmount;
                requested += v.Value;
            }
            if (requested > available.Total + 0.005m)
                throw new ValidationAppException("validation.transfer_paid_balance_exceeds",
                    new Dictionary<string, string>
                    {
                        ["available"] = available.Total.ToString("N2"),
                        ["requested"] = requested.ToString("N2"),
                        ["booking"] = group.First().SourceBookingNo ?? "—"
                    });
            foreach (var line in group)
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE service_transfer_lines
                    SET amount = @Amount, net_amount = @NetAmount, tax_amount = @TaxAmount,
                        paid_amount = @PaidAmount, cash_paid_amount = @CashPaidAmount
                    WHERE id = @Id
                    """, line, tx, cancellationToken: ct));
        }

        foreach (var line in lines)
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE booking_lines
                SET reserved_qty = reserved_qty - @quantity,
                    transferred_qty = transferred_qty + @quantity
                WHERE id = @id AND reserved_qty >= @quantity
                """, new { quantity = line.Quantity, id = line.FromBookingLineId }, tx,
                cancellationToken: ct));
            if (affected == 0)
                throw new ValidationAppException("validation.transfer_quantity_exceeds");
        }

        var total = Math.Round(lines.Sum(l => l.Amount), 2, MidpointRounding.AwayFromZero);
        var expiresAt = lines.Where(l => l.ExpiresAt is not null)
            .Select(l => l.ExpiresAt).Min();
        var bookingId = Guid.CreateVersion7();
        var bookNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('BOOK'::varchar, @branchId::uuid, @date::date,
                                        'BK'::varchar, 6::smallint)
            """, new { branchId = head.BranchId, date = head.DocDate.Date }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO bookings
                (id, branch_id, doc_no, booking_date, status, customer_id, source,
                 total_amount, expires_at, notes, created_by)
            VALUES (@bookingId, @branchId, @bookNo, @date, 'confirmed', @toCustomerId,
                    'transfer', @total, @expiresAt, @notes, @userId)
            """, new
        {
            bookingId, branchId = head.BranchId, bookNo, date = head.DocDate.Date,
            toCustomerId = head.ToCustomerId, total, expiresAt,
            notes = $"تحويل خدمات {head.DocNo}", userId
        }, tx, cancellationToken: ct));

        foreach (var line in lines)
        {
            var targetLineId = Guid.CreateVersion7();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO booking_lines
                    (id, booking_id, line_no, item_id, unit_id, warehouse_id, quantity,
                     unit_price, discount_percent, tax_id, net_amount, tax_amount,
                     total_amount, reserved_qty, transferred_qty, operation_type, employee_id)
                VALUES (@targetLineId, @bookingId, @LineNo, @ItemId, @UnitId, @WarehouseId,
                        @Quantity, @UnitPrice, @DiscountPercent, @TaxId, @NetAmount,
                        @TaxAmount, @Amount, @Quantity, -@Quantity, @OperationType, @EmployeeId)
                """, new
            {
                targetLineId, bookingId, line.LineNo, line.ItemId, line.UnitId,
                line.WarehouseId, line.Quantity, line.UnitPrice, line.DiscountPercent,
                line.TaxId, line.NetAmount, line.TaxAmount, line.Amount,
                line.OperationType, line.EmployeeId
            }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE service_transfer_lines SET target_booking_line_id = @targetLineId
                WHERE id = @Id
                """, new { targetLineId, line.Id }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO service_transfer_paid_allocations
                    (transfer_line_id, source_booking_id, target_booking_id,
                     source_booking_line_id, target_booking_line_id, transfer_value,
                     paid_amount, cash_paid_amount, created_by)
                VALUES (@Id, @SourceBookingId, @bookingId, @FromBookingLineId,
                        @targetLineId, @Amount, @PaidAmount, @CashPaidAmount, @userId)
                ON CONFLICT (transfer_line_id) DO NOTHING
                """, new
            {
                line.Id, line.SourceBookingId, bookingId, line.FromBookingLineId,
                targetLineId, line.Amount, line.PaidAmount, line.CashPaidAmount, userId
            }, tx, cancellationToken: ct));
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE service_transfers
            SET target_booking_id = @bookingId, total_amount = @total,
                total_quantity = @totalQty
            WHERE id = @transferId
            """, new
        {
            bookingId, total, totalQty = lines.Sum(l => l.Quantity), transferId
        }, tx, cancellationToken: ct));
        return bookingId;
    }
}
