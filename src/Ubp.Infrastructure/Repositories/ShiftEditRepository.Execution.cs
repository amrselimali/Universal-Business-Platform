using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class ShiftEditRepository
{
    private sealed class EditExecutionRow
    {
        public Guid Id { get; set; }
        public string Status { get; set; } = "";
        public string ExecutionType { get; set; } = ExecutionTypes.Original;
        public bool IsReversed { get; set; }
        public Guid? ShiftId { get; set; }
        public Guid BranchId { get; set; }
        public Guid BookingId { get; set; }
        public Guid CustomerId { get; set; }
        public string ExecutionMode { get; set; } = ItemExecutionModes.Reserved;
        public bool RequiresDirectExecutor { get; set; }
        public DateOnly ExecutionDate { get; set; }
        public Guid LineId { get; set; }
        public Guid BookingLineId { get; set; }
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public Guid? EmployeeId { get; set; }
        public decimal NetAmount { get; set; }
        public decimal TaxAmount { get; set; }
        public decimal TotalAmount { get; set; }
        public decimal CostTotal { get; set; }
        public decimal UnitCost { get; set; }
        public decimal MeterUnits { get; set; }
        public Guid? MeteredAssetId { get; set; }
        public bool ItemIsMetered { get; set; }
        public Guid? ItemMeteredAssetId { get; set; }
        public Guid ItemId { get; set; }
        public Guid UnitId { get; set; }
        public Guid? WarehouseId { get; set; }
        public decimal BookedQty { get; set; }
        public decimal DeliveredQty { get; set; }
        public string BookingStatus { get; set; } = "";
        public decimal CancelledQty { get; set; }
    }

    /// <summary>تعديل خدمة منفذة: الأصل للأثر + عكسي سالب + معدّل مسودة يُرحَّل مع الشفت.</summary>
    private static async Task<bool> ApplyExecutionAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ShiftLineEditInput input, Guid userId, CancellationToken ct)
    {
        if (input.LineId is not { } lineId)
            throw new ValidationAppException("validation.required_fields");
        var e = await connection.QuerySingleOrDefaultAsync<EditExecutionRow>(new CommandDefinition("""
            SELECT be.id AS Id, be.status AS Status, be.execution_type AS ExecutionType,
                   be.is_reversed AS IsReversed, be.shift_id AS ShiftId, be.branch_id AS BranchId,
                   be.booking_id AS BookingId, b.customer_id AS CustomerId,
                   i.execution_mode AS ExecutionMode,
                   i.requires_direct_executor AS RequiresDirectExecutor,
                   be.execution_date AS ExecutionDate,
                   el.id AS LineId,
                   el.booking_line_id AS BookingLineId,
                   el.quantity AS Quantity, el.unit_price AS UnitPrice,
                   el.employee_id AS EmployeeId, el.net_amount AS NetAmount,
                   el.tax_amount AS TaxAmount, el.total_amount AS TotalAmount,
                   el.cost_total AS CostTotal, el.meter_units AS MeterUnits,
                   el.unit_cost AS UnitCost, el.metered_asset_id AS MeteredAssetId,
                   i.is_metered AS ItemIsMetered,
                   i.metered_asset_id AS ItemMeteredAssetId,
                   el.item_id AS ItemId, el.unit_id AS UnitId,
                   el.warehouse_id AS WarehouseId,
                   bl.quantity AS BookedQty, bl.delivered_qty AS DeliveredQty
            FROM booking_executions be
            JOIN booking_execution_lines el ON el.execution_id = be.id
            JOIN booking_lines bl ON bl.id = el.booking_line_id
            JOIN bookings b ON b.id = be.booking_id
            JOIN items i ON i.id = el.item_id
            WHERE be.id = @docId AND el.id = @lineId
            FOR UPDATE OF be, el, bl
            """, new { docId = input.DocId, lineId }, tx, cancellationToken: ct))
            ?? throw new NotFoundAppException();

        // تعديل الحقول تباعًا: بعد إنشاء العكسي/المعدّل نحول الحقول التالية إلى المعدّل المسودة.
        if (e.IsReversed)
            return await RedirectToAdjustedAsync(connection, tx, input, userId, ct);

        if (input.Field == "customer")
            return await ChangeExecutionCustomerAsync(connection, tx, input, e, userId, ct);

        // ملحق الجلسة لا يُعدَّل من تعديل الشفت؛ يُحذف وحده ويُسجَّل من جديد — 0374.
        if (e.ExecutionType == ExecutionTypes.Supplement)
            throw new ValidationAppException("validation.supplement_delete_only");
        if (e.Status is not (ExecutionStatuses.Draft or ExecutionStatuses.Posted) ||
            e.IsReversed || e.ExecutionType == ExecutionTypes.Reversal)
            throw new ValidationAppException("validation.shift_edit_locked");
        var hasChild = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM booking_executions
                           WHERE parent_execution_id = @id AND execution_type = 'REVERSAL')
            """, new { id = e.Id }, tx, cancellationToken: ct));
        if (hasChild) throw new ValidationAppException("validation.shift_edit_locked");

        var newQty = input.Field == "quantity" ? Dec(input.NewValue) : e.Quantity;
        var newPrice = input.Field == "unit_price" ? Dec(input.NewValue) : e.UnitPrice;
        var newEmployee = input.Field == "employee" ? GuidOrNull(input.NewValue) : e.EmployeeId;
        var newMeter = input.Field == "meter_units" ? Dec(input.NewValue) : e.MeterUnits;
        var newMeterAsset = e.MeteredAssetId;
        if (newQty <= 0) throw new ValidationAppException("validation.quantity_invalid");
        if (newPrice < 0) throw new ValidationAppException("validation.amount_invalid");
        if (input.Field == "meter_units")
        {
            // عدد البلصات مربوط بعدّاد أصل ثابت: لا تعديل بلا أصل، ولا قيمة سالبة، ويُعدَّل العداد نفسه.
            if (e.MeteredAssetId is null)
                throw new ValidationAppException("validation.item_not_metered");
            if (newMeter < 0) throw new ValidationAppException("validation.meter_value_invalid");
        }
        if (input.Field == "meter_asset")
        {
            // تغيير جهاز الجلسة: لا إفراغ ولا إضافة لتنفيذ أصله بلا جهاز،
            // والجديد عدّاد نشط في فرع الشفت ومرتبط بالصنف إن كان مربوطاً.
            if (!e.ItemIsMetered || e.MeteredAssetId is null)
                throw new ValidationAppException("validation.item_not_metered");
            newMeterAsset = GuidOrNull(input.NewValue)
                ?? throw new ValidationAppException("validation.asset_meter_required");
            if (newMeterAsset != e.MeteredAssetId)
            {
                var assetOk = await connection.ExecuteScalarAsync<bool>(
                    new CommandDefinition("""
                    SELECT EXISTS (SELECT 1 FROM fixed_assets
                    WHERE id = @id AND is_metered AND status = 'ACTIVE'
                      AND branch_id = @branchId
                      AND (CAST(@itemAssetId AS uuid) IS NULL OR id = @itemAssetId))
                    """, new { id = newMeterAsset, branchId = e.BranchId,
                        itemAssetId = e.ItemMeteredAssetId }, tx, cancellationToken: ct));
                if (!assetOk)
                    throw new ValidationAppException("validation.asset_not_metered");
            }
        }
        if (input.Field == "employee" && ItemExecutionModes.IsDirect(e.ExecutionMode))
        {
            // الدكتور المنفذ لتنفيذ مباشر من تعديل بيانات الشفت (0372): نشط ومنفذ
            // خدمة ومرتبط بفرع الشفت، وإفراغه ممنوع إن كان الصنف يشترطه.
            if (newEmployee is null)
            {
                if (e.RequiresDirectExecutor)
                    throw new ValidationAppException("validation.direct_executor_required");
            }
            else
            {
                var executorOk = await connection.ExecuteScalarAsync<bool>(
                    new CommandDefinition("""
                    SELECT EXISTS (
                        SELECT 1 FROM employees emp
                        WHERE emp.id = @employeeId AND emp.is_active
                          AND emp.is_service_executor
                          AND ((emp.branch_id IS NULL AND NOT EXISTS (
                                    SELECT 1 FROM employee_branches eb
                                    WHERE eb.employee_id = emp.id))
                               OR emp.branch_id = @branchId
                               OR EXISTS (SELECT 1 FROM employee_branches eb
                                          WHERE eb.employee_id = emp.id
                                            AND eb.branch_id = @branchId)))
                    """, new { employeeId = newEmployee.Value, branchId = e.BranchId },
                    tx, cancellationToken: ct));
                if (!executorOk)
                    throw new ValidationAppException("validation.direct_executor_branch");
            }
        }
        var delta = newQty - e.Quantity;
        if (delta > 0 && newQty > e.BookedQty - e.DeliveredQty + e.Quantity)
            throw new ValidationAppException("validation.booking_quantity_exceeds_remaining");
        if (delta == 0 && newPrice == e.UnitPrice && newEmployee == e.EmployeeId &&
            newMeter == e.MeterUnits && newMeterAsset == e.MeteredAssetId) return true;

        var qtyRatio = e.Quantity == 0 ? 1 : newQty / e.Quantity;
        var priceRatio = e.UnitPrice == 0 ? 1 : newPrice / e.UnitPrice;
        var net = Math.Round(e.NetAmount * qtyRatio * priceRatio, 2, MidpointRounding.AwayFromZero);
        var tax = Math.Round(e.TaxAmount * qtyRatio * priceRatio, 2, MidpointRounding.AwayFromZero);
        var total = Math.Round(e.TotalAmount * qtyRatio * priceRatio, 2,
            MidpointRounding.AwayFromZero);

        // المعدّل ما زال مسودة: تُحدَّث قيمه مباشرة بدل إنشاء سلسلة عكس/تعديل جديدة.
        if (e.Status == ExecutionStatuses.Draft && e.ExecutionType == ExecutionTypes.Adjusted)
            return await UpdateDraftExecutionAsync(connection, tx, e, newQty, newPrice, newEmployee,
                net, tax, total, delta, newMeter, newMeterAsset, input.Field, userId, ct);

        var targetShiftId = await ResolveExecutionShiftAsync(connection, tx, e, ct);

        var reversalStatus = e.Status == ExecutionStatuses.Posted
            ? ExecutionStatuses.Draft : ExecutionStatuses.Cancelled;
        // تصحيح الجهاز وحده، وتعيين الدكتور المنفذ وحده لتنفيذ مباشر (0372)،
        // يبقيان بتاريخ التنفيذ الأصلي فلا تنتقل عمولة الجلسة لفترة أخرى.
        DateOnly? pairDate = input.Field == "meter_asset"
            || (input.Field == "employee" && ItemExecutionModes.IsDirect(e.ExecutionMode))
            ? e.ExecutionDate : null;
        var reversalId = await InsertExecutionAsync(connection, tx, e, ExecutionTypes.Reversal,
            e.Id, targetShiftId, reversalStatus, pairDate, userId, ct);
        // العكسي على الجهاز القديم والمعدّل على الجديد، فينتقل المستهلك
        // وقراءة العداد بين الجهازين عند الترحيل بلا تغيير البلصات نفسها.
        await InsertExecutionLineAsync(connection, tx, reversalId, e, -e.Quantity,
            -e.NetAmount, -e.TaxAmount, -e.TotalAmount, -e.CostTotal, -e.MeterUnits,
            e.UnitPrice, e.EmployeeId, e.MeteredAssetId, ct);

        var adjustedId = await InsertExecutionAsync(connection, tx, e, ExecutionTypes.Adjusted,
            e.Id, targetShiftId, ExecutionStatuses.Draft, pairDate, userId, ct);
        await InsertExecutionLineAsync(connection, tx, adjustedId, e, newQty, net, tax, total,
            0, newMeter, newPrice, newEmployee, newMeterAsset, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_executions
            SET is_reversed = true, reversed_at = now(),
                status = CASE WHEN status = 'draft' THEN 'cancelled' ELSE status END
            WHERE id = @id
            """, new { id = e.Id }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_lines
            SET delivered_qty = GREATEST(delivered_qty - @oldQty + @newQty, 0),
                reserved_qty = GREATEST(reserved_qty - @delta, 0),
                employee_id = CASE WHEN @changeEmployee THEN @employee ELSE employee_id END
            WHERE id = @id
            """, new
        {
            oldQty = e.Quantity, newQty, delta, id = e.BookingLineId,
            changeEmployee = input.Field == "employee", employee = newEmployee
        }, tx, cancellationToken: ct));

        if (e.WarehouseId is { } warehouseId && delta != 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE stock_balances
                SET reserved_qty = GREATEST(reserved_qty - @delta, 0), updated_at = now()
                WHERE item_id = @itemId AND warehouse_id = @warehouseId
                """, new { delta, itemId = e.ItemId, warehouseId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings b
            SET status = CASE WHEN NOT EXISTS (
                    SELECT 1 FROM booking_lines l
                    WHERE l.booking_id = b.id
                      AND (l.quantity - l.delivered_qty - l.cancelled_qty) > 0)
                THEN 'completed' ELSE 'partially_delivered' END,
                updated_by = @userId
            WHERE b.id = @bookingId
            """, new { bookingId = e.BookingId, userId }, tx, cancellationToken: ct));

        if (targetShiftId is null)
        {
            var allowNegative = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT allow_negative_stock FROM app_settings LIMIT 1", transaction: tx,
                cancellationToken: ct));
            if (reversalStatus == ExecutionStatuses.Draft)
                await BookingExecutionRepository.PostExecutionCoreAsync(connection, tx,
                    reversalId, userId, allowNegative, ct);
            await BookingExecutionRepository.PostExecutionCoreAsync(connection, tx, adjustedId,
                userId, allowNegative, ct);
        }
        return true;
    }

    /// <summary>
    /// الشفت الذي تُقيَّد عليه مستندات التعديل (العكسي + المعدّل): يبقى في الشفت الأصلي ما دام
    /// مفتوحًا أو لم تُعتمد مراجعته بعد — حتى لو فُتح شفت أحدث للفرع — فلا تنتقل حركة الشفت قيد
    /// المراجعة إلى شفت آخر ولا يختفي سطرها من تقريره (0221). وإلا يُقيَّد على الشفت المفتوح،
    /// وإن لم يوجد يُرحَّل فورًا (null).
    /// </summary>
    private static async Task<Guid?> ResolveExecutionShiftAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, EditExecutionRow e, CancellationToken ct)
    {
        if (e.ShiftId is { } shiftId)
        {
            var state = await connection.QuerySingleOrDefaultAsync<(string? Status, string? ReviewStatus)>(
                new CommandDefinition("""
                SELECT status AS Status, review_status AS ReviewStatus
                FROM cashier_shifts WHERE id = @id
                """, new { id = shiftId }, tx, cancellationToken: ct));
            // لم تُعتمد مراجعته بعد (مفتوح/مغلق بانتظار الإرسال أو المراجعة) ⇒ يبقى فيه.
            if (state.Status is not null && (state.Status == ShiftStatuses.Open ||
                state.ReviewStatus != ShiftReviewStatuses.Reviewed)) return shiftId;
        }
        var open = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM cashier_shifts
            WHERE branch_id = @branchId AND status = 'open'
            ORDER BY opened_at DESC LIMIT 1
            """, new { branchId = e.BranchId }, tx, cancellationToken: ct));
        return open;
    }

    private static async Task<Guid> InsertExecutionAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, EditExecutionRow e, string type, Guid? parentId, Guid? shiftId,
        string status, DateOnly? executionDate, Guid userId, CancellationToken ct)
    {
        var id = Guid.CreateVersion7();
        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EXECUTION'::varchar, @branchId::uuid, current_date,
                                        'EX'::varchar, 6::smallint)
            """, new { branchId = e.BranchId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO booking_executions
                (id, branch_id, doc_no, execution_date, booking_id, status, execution_type,
                 parent_execution_id, shift_id, notes, created_by)
            VALUES (@id, @branchId, @docNo, COALESCE(@executionDate, current_date),
                    @bookingId, @status, @type,
                    @parentId, @shiftId, @notes, @userId)
            """, new
        {
            id, branchId = e.BranchId, docNo, executionDate, bookingId = e.BookingId, status,
            type, parentId,
            shiftId, notes = type == ExecutionTypes.Reversal ? "عكس تنفيذ خدمة" : "تنفيذ معدّل",
            userId
        }, tx, cancellationToken: ct));
        return id;
    }

    private static Task InsertExecutionLineAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid executionId, EditExecutionRow e, decimal quantity,
        decimal net, decimal tax, decimal total, decimal costTotal, decimal meterUnits,
        decimal unitPrice, Guid? employeeId, Guid? meteredAssetId, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO booking_execution_lines
                (id, execution_id, booking_line_id, item_id, unit_id, warehouse_id, quantity,
                 unit_cost, cost_total, metered_asset_id, meter_units, employee_id, unit_price,
                 net_amount, tax_amount, total_amount)
            VALUES (@id, @executionId, @bookingLineId, @itemId, @unitId, @warehouseId, @quantity,
                    @unitCost, @costTotal, @meteredAssetId, @meterUnits, @employeeId, @unitPrice,
                    @net, @tax, @total)
            """, new
        {
            id = Guid.CreateVersion7(), executionId, bookingLineId = e.BookingLineId,
            itemId = e.ItemId, unitId = e.UnitId, warehouseId = e.WarehouseId, quantity,
            unitCost = e.UnitCost, costTotal, meteredAssetId, meterUnits,
            employeeId, unitPrice, net, tax, total
        }, tx, cancellationToken: ct));
}
