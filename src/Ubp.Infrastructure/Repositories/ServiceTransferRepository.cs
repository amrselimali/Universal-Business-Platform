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

    /// <summary>إنشاء مسودة تحويل (بلا أي أثر على الحسابات أو أرصدة العميل حتى الترحيل).</summary>
    Task<ServiceTransfer> CreateAsync(ServiceTransferInput input, Guid userId,
        CancellationToken ct = default);

    /// <summary>ترحيل التحويل: نقل الكميات والقيمة وإنشاء القيد (من حساب المحوَّل إليه إلى المحوَّل منه).</summary>
    Task<ServiceTransfer> PostAsync(Guid transferId, Guid userId, CancellationToken ct = default);

    Task<ServiceTransfer?> GetAsync(Guid transferId, CancellationToken ct = default);
    Task<IReadOnlyList<ServiceTransfer>> ListAsync(Guid branchId, int limit = 100,
        CancellationToken ct = default);
}

/// <summary>
/// تحويل خدمات/جلسات بين العملاء من نقطة البيع. المسودة لا تُغيّر أي رصيد أو حساب؛
/// وعند الترحيل (اعتماد المراجعة) تُخصم الكمية من رصيد العميل المحوَّل منه وتُضاف — بإنشاء
/// حجز للعميل المحوَّل إليه — ويُنشأ قيد من حساب العميل المحوَّل إليه (مدين) إلى حساب
/// العميل المحوَّل منه (دائن) بقيمة الوحدات المحوَّلة.
/// </summary>
public sealed partial class ServiceTransferRepository : IServiceTransferRepository
{
    private readonly IDbConnectionFactory _factory;
    public ServiceTransferRepository(IDbConnectionFactory factory) => _factory = factory;

    private sealed class SourceLine
    {
        public Guid Id { get; set; }
        public Guid ItemId { get; set; }
        public Guid UnitId { get; set; }
        public Guid WarehouseId { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal ReservedQty { get; set; }
        public Guid CustomerId { get; set; }
        public Guid BranchId { get; set; }
    }

    public async Task<IReadOnlyList<TransferableServiceRow>> ListAvailableAsync(Guid branchId,
        Guid customerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<TransferableServiceRow>(new CommandDefinition("""
            SELECT l.id AS BookingLineId, l.item_id AS ItemId, i.code AS ItemCode,
                   i.name_ar AS ItemName, l.unit_id AS UnitId, l.warehouse_id AS WarehouseId,
                   l.reserved_qty AS RemainingQty, l.unit_price AS UnitPrice
            FROM booking_lines l
            JOIN bookings b ON b.id = l.booking_id
            JOIN items i ON i.id = l.item_id
            WHERE b.branch_id = @branchId AND b.customer_id = @customerId
              AND b.status NOT IN ('cancelled', 'reversed')
              AND l.reserved_qty > 0
            ORDER BY i.name_ar, l.line_no
            """, new { branchId, customerId }, cancellationToken: ct))).ToList();
    }

    public async Task<ServiceTransfer> CreateAsync(ServiceTransferInput input, Guid userId,
        CancellationToken ct = default)
    {
        if (input.BranchId == Guid.Empty || input.FromCustomerId == Guid.Empty ||
            input.ToCustomerId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.FromCustomerId == input.ToCustomerId)
            throw new ValidationAppException("validation.transfer_same_customer");
        if (input.Lines.Count == 0)
            throw new ValidationAppException("validation.document_has_no_lines");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var transferId = Guid.CreateVersion7();
        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('SERVICE_TRANSFER'::varchar, @branchId::uuid,
                                        @date::date, 'TR'::varchar, 6::smallint)
            """, new { branchId = input.BranchId, date = input.DocDate.Date }, tx,
            cancellationToken: ct));

        var totalQty = 0m;
        var totalAmount = 0m;
        var lineNo = 0;
        var rows = new List<(int LineNo, SourceLine Src, decimal Qty, decimal Amount)>();

        foreach (var line in input.Lines)
        {
            if (line.Quantity <= 0)
                throw new ValidationAppException("validation.quantity_positive");

            var src = await connection.QuerySingleOrDefaultAsync<SourceLine>(new CommandDefinition("""
                SELECT l.id AS Id, l.item_id AS ItemId, l.unit_id AS UnitId,
                       l.warehouse_id AS WarehouseId, l.unit_price AS UnitPrice,
                       l.reserved_qty AS ReservedQty, b.customer_id AS CustomerId,
                       b.branch_id AS BranchId
                FROM booking_lines l
                JOIN bookings b ON b.id = l.booking_id
                WHERE l.id = @id AND b.status NOT IN ('cancelled', 'reversed')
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

            var amount = Math.Round(line.Quantity * src.UnitPrice, 2,
                MidpointRounding.AwayFromZero);
            lineNo++;
            totalQty += line.Quantity;
            totalAmount += amount;
            rows.Add((lineNo, src, line.Quantity, amount));
        }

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
                     warehouse_id, quantity, unit_price, amount)
                VALUES (@id, @transferId, @lineNo, @srcLine, @itemId, @unitId, @warehouseId,
                        @quantity, @unitPrice, @amount)
                """, new
            {
                id = Guid.CreateVersion7(), transferId, lineNo = row.LineNo,
                srcLine = row.Src.Id, itemId = row.Src.ItemId, unitId = row.Src.UnitId,
                warehouseId = row.Src.WarehouseId, quantity = row.Qty,
                unitPrice = row.Src.UnitPrice, amount = row.Amount
            }, tx, cancellationToken: ct));
        }

        // نقل الكميات فورًا عند إنشاء المسودة: يظهر في الخدمات المحجوزة ويصبح قابلًا للتنفيذ.
        await ApplyQuantitiesCoreAsync(connection, tx, transferId, userId, ct);

        await tx.CommitAsync(ct);
        return (await GetAsync(transferId, ct))!;
    }

    public async Task<ServiceTransfer> PostAsync(Guid transferId, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PostCoreAsync(connection, tx, transferId, userId, ct);
        await tx.CommitAsync(ct);
        return (await GetAsync(transferId, ct))!;
    }

    /// <summary>
    /// ترحيل التحويل داخل معاملة قائمة (يُستخدم أيضًا عند اعتماد مراجعة الشفت).
    /// </summary>
    public static async Task PostCoreAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid transferId, Guid userId, CancellationToken ct = default)
    {
        var head = await connection.QuerySingleOrDefaultAsync<(Guid Id, Guid BranchId,
            string? DocNo, DateTime DocDate, Guid FromCustomerId, Guid ToCustomerId, string Status,
            Guid? TargetBookingId)>(new CommandDefinition("""
            SELECT id AS Id, branch_id AS BranchId, doc_no AS DocNo, doc_date AS DocDate,
                   from_customer_id AS FromCustomerId, to_customer_id AS ToCustomerId,
                   status AS Status, target_booking_id AS TargetBookingId
            FROM service_transfers WHERE id = @transferId FOR UPDATE
            """, new { transferId }, tx, cancellationToken: ct));

        if (head.Id == Guid.Empty) throw new NotFoundAppException();
        if (head.Status != ServiceTransferStatuses.Draft)
            throw new ValidationAppException("validation.transfer_not_draft");

        var lines = (await connection.QueryAsync<(Guid Id, int LineNo, Guid FromBookingLineId,
            Guid ItemId, Guid UnitId, Guid WarehouseId, decimal Quantity, decimal UnitPrice,
            decimal Amount)>(new CommandDefinition("""
            SELECT id AS Id, line_no AS LineNo, from_booking_line_id AS FromBookingLineId,
                   item_id AS ItemId, unit_id AS UnitId, warehouse_id AS WarehouseId,
                   quantity AS Quantity, unit_price AS UnitPrice, amount AS Amount
            FROM service_transfer_lines WHERE transfer_id = @transferId ORDER BY line_no
            """, new { transferId }, tx, cancellationToken: ct))).ToList();
        if (lines.Count == 0)
            throw new ValidationAppException("validation.document_has_no_lines");

        var total = Math.Round(lines.Sum(l => l.Amount), 2, MidpointRounding.AwayFromZero);

        // الكميات تُنقل عند إنشاء المسودة؛ نضمن تطبيقها هنا أيضًا (توافق المسودات القديمة).
        var bookingId = head.TargetBookingId
            ?? await ApplyQuantitiesCoreAsync(connection, tx, transferId, userId, ct);

        // 3) القيد: من حساب العميل المحوَّل إليه (مدين) إلى حساب العميل المحوَّل منه (دائن).
        Guid? entryId = null;
        if (total > 0)
            entryId = await PostTransferEntryAsync(connection, tx, head.BranchId, head.DocDate,
                head.DocNo ?? transferId.ToString("N")[..8], head.FromCustomerId,
                head.ToCustomerId, total, transferId, userId, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE service_transfers
            SET status = 'posted', posted_at = now(), posted_by = @userId,
                journal_entry_id = @entryId, target_booking_id = @bookingId
            WHERE id = @transferId
            """, new { userId, entryId, bookingId, transferId }, tx, cancellationToken: ct));
    }

}
