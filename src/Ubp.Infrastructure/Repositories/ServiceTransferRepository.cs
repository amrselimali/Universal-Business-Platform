using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IServiceTransferRepository
{
    /// <summary>الخدمات/الجلسات المتبقية القابلة للتحويل لعميل داخل الفرع.</summary>
    Task<IReadOnlyList<TransferableServiceRow>> ListAvailableAsync(Guid branchId, Guid customerId,
        CancellationToken ct = default);

    /// <summary>إنشاء مسودة تحويل تنقل الكمية والرصيد المدفوع فوراً؛ القيد عند الترحيل.</summary>
    Task<ServiceTransfer> CreateAsync(ServiceTransferInput input, Guid userId,
        CancellationToken ct = default);

    /// <summary>ترحيل التحويل وإنشاء قيد نقل دفعات العملاء المقدمة بين العميلين.</summary>

    /// <summary>معاينة إصلاح التحويلات القديمة بلا تخصيص رصيد مدفوع في فرع.</summary>
    Task<IReadOnlyList<ServiceTransferRepairRow>> PreviewRepairAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches,
        CancellationToken ct = default);

    /// <summary>تطبيق إصلاح التحويلات المختارة بعد إعادة التحقق داخل معاملة واحدة.</summary>
    Task<ServiceTransferRepairResult> ApplyRepairAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches,
        IReadOnlyCollection<Guid> transferIds, Guid userId, CancellationToken ct = default);

    /// <summary>تحويلات مرحّلة قابلة للعكس الموثق ما لم تُستخدم لدى المستلمة.</summary>
    Task<IReadOnlyList<ServiceTransferRepairRow>> ListPostedForReversalAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches,
        CancellationToken ct = default);

    /// <summary>عكس تحويل مرحّل غير مستخدم بقيد عكسي، دون حذف أي مستند.</summary>
    Task<ServiceTransfer> ReverseAsync(Guid transferId, string? reason, Guid userId,
        CancellationToken ct = default);
    Task<ServiceTransfer> PostAsync(Guid transferId, Guid userId, CancellationToken ct = default);

    Task<ServiceTransfer?> GetAsync(Guid transferId, CancellationToken ct = default);
    Task<IReadOnlyList<ServiceTransfer>> ListAsync(Guid branchId, int limit = 100,
        CancellationToken ct = default);
}

/// <summary>
/// تحويل خدمات/جلسات بين العملاء كنقل رصيد مدفوع: المسودة تنقل الكمية والرصيد
/// المدفوع المقابل فوراً فتظهر المستلمة مسددة، وعند الترحيل يُنشأ قيد مدين دفعات
/// العملاء المقدمة باسم المحوَّل منه ودائنها باسم المحوَّل إليه — 0315.
/// </summary>
public sealed partial class ServiceTransferRepository : IServiceTransferRepository
{
    private readonly IDbConnectionFactory _factory;
    public ServiceTransferRepository(IDbConnectionFactory factory) => _factory = factory;

    private sealed class SourceLine
    {
        public Guid Id { get; set; }
        public Guid BookingId { get; set; }
        public string? BookingNo { get; set; }
        public Guid ItemId { get; set; }
        public Guid UnitId { get; set; }
        public Guid WarehouseId { get; set; }
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal ReservedQty { get; set; }
        public decimal DiscountPercent { get; set; }
        public Guid? TaxId { get; set; }
        public decimal NetAmount { get; set; }
        public decimal TaxAmount { get; set; }
        public decimal TotalAmount { get; set; }
        public string OperationType { get; set; } = ServiceOperationTypes.Normal;
        public Guid? EmployeeId { get; set; }
        public Guid CustomerId { get; set; }
        public Guid BranchId { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
    }

    public async Task<IReadOnlyList<TransferableServiceRow>> ListAvailableAsync(Guid branchId,
        Guid customerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = (await connection.QueryAsync<TransferableServiceRow>(new CommandDefinition("""
            SELECT b.id AS BookingId, b.doc_no AS BookingNo,
                   l.id AS BookingLineId, l.item_id AS ItemId, i.code AS ItemCode,
                   i.name_ar AS ItemName, l.unit_id AS UnitId, l.warehouse_id AS WarehouseId,
                   l.reserved_qty AS RemainingQty, l.unit_price AS UnitPrice,
                   l.quantity AS BookedQty, l.total_amount AS LineTotalAmount
            FROM booking_lines l
            JOIN bookings b ON b.id = l.booking_id
            JOIN items i ON i.id = l.item_id
            WHERE b.branch_id = @branchId AND b.customer_id = @customerId
              AND b.status NOT IN ('draft', 'cancelled', 'reversed')
              AND b.source <> 'appointment'
              AND l.reserved_qty > 0
            ORDER BY i.name_ar, l.line_no
            """, new { branchId, customerId }, cancellationToken: ct))).ToList();
        foreach (var group in rows.GroupBy(r => r.BookingId))
        {
            var available = await AvailablePaidAsync(connection, null, group.Key, ct);
            foreach (var row in group) row.AvailablePaidAmount = available.Total;
        }
        return rows;
    }

    public async Task<ServiceTransfer> CreateAsync(ServiceTransferInput input, Guid userId,
        CancellationToken ct = default)
    {
        if (input.BranchId == Guid.Empty || input.FromCustomerId == Guid.Empty ||
            input.ToCustomerId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.FromCustomerId == input.ToCustomerId)
            throw new ValidationAppException("validation.transfer_same_customer");
        if (input.Lines.Count == 0 || input.Lines.Any(l => l.Quantity <= 0))
            throw new ValidationAppException("validation.quantity_positive");

        // تجميع السطر المصدر المكرر حتى لا تُحجز الكمية أو الرصيد مرتين.
        var requested = input.Lines
            .GroupBy(l => l.FromBookingLineId)
            .Select(g => new ServiceTransferLineInput
            { FromBookingLineId = g.Key, Quantity = g.Sum(l => l.Quantity) })
            .ToList();

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var sources = new List<(SourceLine Src, decimal Qty)>();
        foreach (var line in requested.OrderBy(l => l.FromBookingLineId))
        {
            var src = await connection.QuerySingleOrDefaultAsync<SourceLine>(new CommandDefinition("""
                SELECT l.id AS Id, b.id AS BookingId, b.doc_no AS BookingNo,
                       l.item_id AS ItemId, l.unit_id AS UnitId,
                       l.warehouse_id AS WarehouseId, l.quantity AS Quantity,
                       l.unit_price AS UnitPrice, l.reserved_qty AS ReservedQty,
                       l.discount_percent AS DiscountPercent, l.tax_id AS TaxId,
                       l.net_amount AS NetAmount, l.tax_amount AS TaxAmount,
                       l.total_amount AS TotalAmount, l.operation_type AS OperationType,
                       l.employee_id AS EmployeeId, b.customer_id AS CustomerId,
                       b.branch_id AS BranchId, b.expires_at AS ExpiresAt
                FROM booking_lines l
                JOIN bookings b ON b.id = l.booking_id
                WHERE l.id = @id AND b.status NOT IN ('draft', 'cancelled', 'reversed')
                  AND b.source <> 'appointment'
                FOR UPDATE OF l
                """, new { id = line.FromBookingLineId }, tx, cancellationToken: ct));
            if (src is null || src.Id == Guid.Empty)
                throw new ValidationAppException("validation.transfer_source_not_found");
            if (src.CustomerId != input.FromCustomerId || src.BranchId != input.BranchId)
                throw new ValidationAppException("validation.transfer_source_mismatch");
            if (src.ReservedQty < line.Quantity)
                throw new ValidationAppException("validation.transfer_quantity_exceeds",
                    new Dictionary<string, string>
                    {
                        ["available"] = src.ReservedQty.ToString("N4"),
                        ["requested"] = line.Quantity.ToString("N4")
                    });
            sources.Add((src, line.Quantity));
        }

        // قفل الحجوزات المصدر بترتيب ثابت ثم منع تجاوز الرصيد المدفوع غير المستهلك.
        var rows = new List<(int LineNo, SourceLine Src, decimal Qty, decimal Amount,
            decimal Net, decimal Tax, decimal Cash)>();
        var lineNo = 0;
        foreach (var group in sources.GroupBy(x => x.Src.BookingId).OrderBy(g => g.Key))
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT id FROM bookings WHERE id = @id FOR UPDATE",
                new { id = group.Key }, tx, cancellationToken: ct));
            var available = await AvailablePaidAsync(connection, tx, group.Key, ct);
            var values = group.Select(x =>
            {
                var v = ProportionalValue(x.Qty, x.Src.Quantity, x.Src.TotalAmount,
                    x.Src.NetAmount, x.Src.TaxAmount);
                return (x.Src, x.Qty, v.Value, v.Net, v.Tax);
            }).ToList();
            var requestedValue = values.Sum(v => v.Value);
            if (requestedValue > available.Total + 0.005m)
                throw new ValidationAppException("validation.transfer_paid_balance_exceeds",
                    new Dictionary<string, string>
                    {
                        ["available"] = available.Total.ToString("N2"),
                        ["requested"] = requestedValue.ToString("N2"),
                        ["booking"] = group.First().Src.BookingNo ?? "—"
                    });
            var cashLeft = available.Cash;
            foreach (var v in values)
            {
                var cash = Math.Min(v.Value, cashLeft);
                cashLeft -= cash;
                rows.Add((++lineNo, v.Src, v.Qty, v.Value, v.Net, v.Tax, cash));
            }
        }

        var transferId = Guid.CreateVersion7();
        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('SERVICE_TRANSFER'::varchar, @branchId::uuid,
                                        @date::date, 'TR'::varchar, 6::smallint)
            """, new { branchId = input.BranchId, date = input.DocDate.Date }, tx,
            cancellationToken: ct));
        var totalQty = rows.Sum(r => r.Qty);
        var totalAmount = rows.Sum(r => r.Amount);

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO service_transfers
                (id, branch_id, doc_no, doc_date, from_customer_id, to_customer_id, status,
                 total_quantity, total_amount, notes, created_by)
            VALUES (@transferId, @branchId, @docNo, @date, @fromCustomerId, @toCustomerId, 'draft',
                    @totalQty, @totalAmount, @notes, @userId)
            """, new
        {
            transferId, branchId = input.BranchId, docNo, date = input.DocDate.Date,
            fromCustomerId = input.FromCustomerId, toCustomerId = input.ToCustomerId,
            totalQty, totalAmount, notes = input.Notes, userId
        }, tx, cancellationToken: ct));

        foreach (var row in rows)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO service_transfer_lines
                    (id, transfer_id, line_no, from_booking_line_id, item_id, unit_id,
                     warehouse_id, quantity, unit_price, amount, net_amount, tax_amount,
                     paid_amount, cash_paid_amount)
                VALUES (@id, @transferId, @lineNo, @srcLine, @itemId, @unitId, @warehouseId,
                        @quantity, @unitPrice, @amount, @net, @tax, @amount, @cash)
                """, new
            {
                id = Guid.CreateVersion7(), transferId, lineNo = row.LineNo,
                srcLine = row.Src.Id, itemId = row.Src.ItemId, unitId = row.Src.UnitId,
                warehouseId = row.Src.WarehouseId, quantity = row.Qty,
                unitPrice = row.Src.UnitPrice, amount = row.Amount, net = row.Net,
                tax = row.Tax, cash = row.Cash
            }, tx, cancellationToken: ct));
        }

        // نقل الكمية والرصيد المدفوع فوراً عند المسودة؛ القيد المالي عند الترحيل.
        await ApplyQuantitiesCoreAsync(connection, tx, transferId, userId, ct);
        await tx.CommitAsync(ct);
        return (await GetAsync(transferId, ct))!;
    }

}
