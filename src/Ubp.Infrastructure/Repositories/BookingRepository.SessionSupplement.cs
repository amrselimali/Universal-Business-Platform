using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// «ملحق جلسة» — 0374: حفظ واحد يولّد سطر تنفيذ ملحق (كمية صفر، إيراد
/// وبلصات إضافية بنفس خصائص الجلسة الأصلية) واستحقاقًا على الحجز، وإيصال
/// سداد اختياريًا مرتبطًا به. قيمة الحجز وكمياته لا تُمسّ، والباقي غير
/// المنفذ كما هو. إيراد الملحق كالأصل: مسودة على شفت الأصل إن كان مسودة،
/// ومسودة على الشفت الحالي إن كان الأصل مرحّلًا مجمدًا، ويُرحَّل مع اعتماد
/// مراجعة شفته — لا ترحيل فوري كتصحيح السعر، إلا بلا أي شفت كالتنفيذ العادي.
/// </summary>
public sealed partial class BookingRepository
{
    /// <summary>الجلسات المنفذة الفعّالة فقط لاختيار الأصلية؛ غير المنفذ لا يظهر.</summary>
    public async Task<IReadOnlyList<SupplementOriginalSession>> ListSupplementSessionsAsync(
        Guid lineId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<SupplementOriginalSession>(new CommandDefinition("""
            SELECT be.id AS ExecutionId, el.id AS ExecutionLineId, be.doc_no AS DocNo,
                   be.execution_date AS ExecutionDate, be.status AS Status,
                   be.shift_id AS ShiftId, el.quantity AS Quantity,
                   el.meter_units AS MeterUnits, el.total_amount AS TotalAmount,
                   el.employee_id AS EmployeeId, e.name_ar AS EmployeeName,
                   fa.name_ar AS DeviceName, el.item_id AS ItemId,
                   i.category_id AS ItemCategoryId, i.is_metered AS ItemIsMetered,
                   be.branch_id AS BranchId
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            JOIN items i ON i.id = el.item_id
            LEFT JOIN employees e ON e.id = el.employee_id
            LEFT JOIN fixed_assets fa ON fa.id = el.metered_asset_id
            WHERE el.booking_line_id = @lineId
              AND be.status IN ('draft', 'posted')
              AND NOT COALESCE(be.is_reversed, false)
              AND be.execution_type IN ('ORIGINAL', 'ADJUSTED')
              AND el.quantity > 0
            ORDER BY be.execution_date, be.created_at, el.id
            """, new { lineId }, cancellationToken: ct))).ToList();
    }

    private sealed class SupplementOriginal
    {
        public Guid ExecutionId { get; set; }
        public Guid ExecutionLineId { get; set; }
        public Guid BookingId { get; set; }
        public Guid BranchId { get; set; }
        public Guid CustomerId { get; set; }
        public string BookingStatus { get; set; } = "";
        public string BookingSource { get; set; } = "";
        public string Status { get; set; } = "";
        public Guid? ShiftId { get; set; }
        public DateOnly ExecutionDate { get; set; }
        public Guid ItemId { get; set; }
        public Guid UnitId { get; set; }
        public Guid? WarehouseId { get; set; }
        public Guid? EmployeeId { get; set; }
        public Guid? MeteredAssetId { get; set; }
        public decimal NetAmount { get; set; }
        public decimal TotalAmount { get; set; }
        public bool ItemIsMetered { get; set; }
        public string OperationType { get; set; } = ServiceOperationTypes.Normal;
    }

    public async Task<BookingSessionSupplementResult> CreateSessionSupplementAsync(
        BookingSessionSupplementInput input, Guid userId, bool allowNegative,
        Guid? selfieDefaultEmployeeId, CancellationToken ct = default)
    {
        if (input.BookingId == Guid.Empty || input.LineId == Guid.Empty ||
            input.OriginalExecutionLineId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.Amount <= 0)
            throw new ValidationAppException("validation.supplement_amount_invalid");
        if (input.ExtraPulses < 0)
            throw new ValidationAppException("validation.supplement_pulses_invalid");
        if (string.IsNullOrWhiteSpace(input.Reason))
            throw new ValidationAppException("validation.supplement_reason_required");
        var amount = Math.Round(input.Amount, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0)
            throw new ValidationAppException("validation.supplement_amount_invalid");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var original = await connection.QuerySingleOrDefaultAsync<SupplementOriginal>(
            new CommandDefinition("""
            SELECT be.id AS ExecutionId, el.id AS ExecutionLineId,
                   be.booking_id AS BookingId, be.branch_id AS BranchId,
                   b.customer_id AS CustomerId, b.status AS BookingStatus,
                   b.source AS BookingSource, be.status AS Status,
                   be.shift_id AS ShiftId, be.execution_date AS ExecutionDate,
                   el.item_id AS ItemId, el.unit_id AS UnitId,
                   el.warehouse_id AS WarehouseId, el.employee_id AS EmployeeId,
                   el.metered_asset_id AS MeteredAssetId,
                   el.net_amount AS NetAmount, el.total_amount AS TotalAmount,
                   i.is_metered AS ItemIsMetered, bl.operation_type AS OperationType
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            JOIN booking_lines bl ON bl.id = el.booking_line_id
            JOIN bookings b ON b.id = be.booking_id
            JOIN items i ON i.id = el.item_id
            WHERE el.id = @id AND el.booking_line_id = @lineId
              AND be.booking_id = @bookingId
              AND be.status IN ('draft', 'posted')
              AND NOT COALESCE(be.is_reversed, false)
              AND be.execution_type IN ('ORIGINAL', 'ADJUSTED')
              AND el.quantity > 0
            FOR UPDATE OF be, el, bl, b
            """, new { id = input.OriginalExecutionLineId, lineId = input.LineId,
                bookingId = input.BookingId }, tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.supplement_original_not_found");
        if (original.BranchId != input.BranchId)
            throw new ValidationAppException("validation.supplement_original_not_found");
        if (original.BookingStatus is "cancelled" or "reversed" or "draft" ||
            original.BookingSource == BookingSources.Appointment)
            throw new ValidationAppException("validation.booking_not_confirmed");
        if (original.ItemIsMetered && input.ExtraPulses <= 0)
            throw new ValidationAppException("validation.meter_units_required");
        if (!original.ItemIsMetered && input.ExtraPulses > 0)
            throw new ValidationAppException("validation.item_not_metered");
        if (original.OperationType == ServiceOperationTypes.Gift)
            throw new ValidationAppException("validation.supplement_gift_not_allowed");

        // صافي الملحق بنفس نسبة الأصل (حصة الدكتور الخارجي/الضريبة كما هي):
        // مبلغ 50 على جلسة صافيها 35% يدخل إيراده 17.50 وحصة الدكتور 32.50.
        var net = original.TotalAmount > 0
            ? Math.Round(amount * original.NetAmount / original.TotalAmount, 2,
                MidpointRounding.AwayFromZero)
            : amount;
        if (net < 0 || net > amount) net = amount;
        var tax = Math.Round(amount - net, 2, MidpointRounding.AwayFromZero);
        // المنفذ يرث الأصلية؛ سيلفي بلا منفذ أصلي تأخذ الدكتور الافتراضي المفروض.
        var employeeId = original.EmployeeId ?? selfieDefaultEmployeeId;

        // شفت الملحق: شفت الأصل المسودة نفسه، وإلا الشفت الحالي (مفتوح ثم
        // بانتظار المراجعة)؛ بلا شفت يُرحَّل فورًا كتنفيذ بلا شفت.
        var shiftId = original.Status == ExecutionStatuses.Draft && original.ShiftId is not null
            ? original.ShiftId
            : await ShiftPostingGate.DeferralShiftIdAsync(connection, tx,
                original.BranchId, ct, includeAwaitingReview: true);

        var executionId = Guid.CreateVersion7();
        var executionLineId = Guid.CreateVersion7();
        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EXECUTION'::varchar, @branchId::uuid, @date::date,
                                        'EX'::varchar, 6::smallint)
            """, new { branchId = original.BranchId, date = DateTime.UtcNow.Date }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO booking_executions
                (id, branch_id, doc_no, execution_date, booking_id, status, execution_type,
                 parent_execution_id, shift_id, notes, created_by)
            VALUES (@id, @branchId, @docNo, @date, @bookingId, 'draft', 'SUPPLEMENT',
                    @parentId, @shiftId, @notes, @userId)
            """, new { id = executionId, branchId = original.BranchId, docNo,
                date = original.ExecutionDate, bookingId = original.BookingId,
                parentId = original.ExecutionId, shiftId,
                notes = "ملحق جلسة — " + input.Reason.Trim(), userId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO booking_execution_lines
                (id, execution_id, booking_line_id, item_id, unit_id, warehouse_id, quantity,
                 unit_cost, cost_total, metered_asset_id, meter_units, employee_id, unit_price,
                 net_amount, tax_amount, total_amount)
            VALUES (@id, @executionId, @lineId, @itemId, @unitId, @warehouseId, 0,
                    0, 0, @assetId, @pulses, @employeeId, @amount, @net, @tax, @amount)
            """, new { id = executionLineId, executionId, lineId = input.LineId,
                itemId = original.ItemId, unitId = original.UnitId,
                warehouseId = original.WarehouseId, assetId = original.MeteredAssetId,
                pulses = input.ExtraPulses, employeeId, amount, net, tax }, tx,
            cancellationToken: ct));

        var supplementId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO booking_session_supplements
                (id, booking_id, booking_line_id, original_execution_id,
                 original_execution_line_id, execution_id, execution_line_id,
                 branch_id, customer_id, amount, extra_pulses, reason, created_by)
            VALUES (@id, @bookingId, @lineId, @originalId, @originalLineId,
                    @executionId, @executionLineId, @branchId, @customerId,
                    @amount, @pulses, @reason, @userId)
            """, new { id = supplementId, bookingId = original.BookingId,
                lineId = input.LineId, originalId = original.ExecutionId,
                originalLineId = original.ExecutionLineId, executionId, executionLineId,
                branchId = original.BranchId, customerId = original.CustomerId,
                amount, pulses = input.ExtraPulses, reason = input.Reason.Trim(), userId },
            tx, cancellationToken: ct));

        Guid? voucherId = null;
        string? voucherNo = null;
        string? voucherStatus = null;
        if (input.TreasuryId is { } treasuryId && treasuryId != Guid.Empty)
            (voucherId, voucherNo, voucherStatus) = await CreateSupplementReceiptAsync(
                connection, tx, supplementId, original, treasuryId, amount,
                input.Reason.Trim(), userId, ct);

        var executionStatus = ExecutionStatuses.Draft;
        if (shiftId is null)
        {
            await BookingExecutionRepository.PostExecutionCoreAsync(connection, tx,
                executionId, userId, allowNegative, ct);
            executionStatus = ExecutionStatuses.Posted;
        }

        await tx.CommitAsync(ct);
        return new BookingSessionSupplementResult
        {
            Id = supplementId, BookingId = original.BookingId, LineId = input.LineId,
            BranchId = original.BranchId, ExecutionId = executionId,
            ExecutionDocNo = docNo, ExecutionStatus = executionStatus, ShiftId = shiftId,
            Amount = amount, ExtraPulses = input.ExtraPulses,
            VoucherId = voucherId, VoucherNo = voucherNo, VoucherStatus = voucherStatus
        };
    }
}
