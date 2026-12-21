using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>إنشاء جلسة موظف وقيدها المسودة المربوط بالشفت — 0280.</summary>
public sealed partial class EmployeeSessionRepository
{
    public async Task<EmployeeSession> CreateAsync(EmployeeSessionInput input, Guid userId,
        CancellationToken ct = default)
    {
        if (input.BranchId == Guid.Empty || input.EmployeeId == Guid.Empty ||
            input.ItemId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.Quantity <= 0)
            throw new ValidationAppException("validation.employee_session_quantity");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // الجلسة تُسجَّل داخل الشفت المفتوح للفرع — الترحيل معه بعد المراجعة.
        var shiftId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM cashier_shifts
            WHERE branch_id = @branchId AND status = 'open'
            ORDER BY opened_at DESC LIMIT 1
            """, new { branchId = input.BranchId }, tx, cancellationToken: ct));
        if (shiftId is null) throw new ValidationAppException("pos.open_shift_first");

        // الموظف المرتبط بفرع الشفت (أساسي أو إضافي — 0327).
        var employee = await connection.QuerySingleOrDefaultAsync<SessionEmployee>(
            new CommandDefinition("""
            SELECT id AS Id, name_ar AS NameAr FROM employees
            WHERE id = @id AND is_active
              AND EXISTS (SELECT 1 FROM employee_branches eb
                          WHERE eb.employee_id = employees.id
                            AND eb.branch_id = @branchId)
            """, new { id = input.EmployeeId, branchId = input.BranchId }, tx,
            cancellationToken: ct))
            ?? throw new ValidationAppException("validation.employee_not_found");

        var item = await connection.QuerySingleOrDefaultAsync<SessionItem>(new CommandDefinition("""
            SELECT i.id AS Id, i.name_ar AS NameAr, i.base_unit_id AS UnitId,
                   i.item_type AS ItemType, i.is_metered AS IsMetered,
                   i.metered_asset_id AS MeteredAssetId,
                   i.price_includes_tax AS PriceIncludesTax,
                   COALESCE(i.default_price,
                            (SELECT iu.sale_price FROM item_units iu
                             WHERE iu.item_id = i.id AND iu.unit_id = i.base_unit_id), 0)
                       AS DefaultPrice,
                   COALESCE((SELECT t.rate FROM taxes t WHERE t.id = i.tax_id), 0) AS TaxRate
            FROM items i
            WHERE i.id = @id AND i.is_active AND i.item_type IN ('GOODS', 'SERVICE')
              AND (i.branch_id IS NULL OR i.branch_id = @branchId)
            """, new { id = input.ItemId, branchId = input.BranchId }, tx,
            cancellationToken: ct))
            ?? throw new ValidationAppException("validation.item_not_found");

        // المنتج يُخصم من مخزن نقطة البيع المختار عند اعتماد المراجعة (0282)؛
        // الخدمة بلا مخزن وبلا حركة مخزون. المخزن لازم يكون نشطًا ومتاحًا للفرع
        // (بلا ربط فروع أو مربوط بهذا الفرع — نفس قائمة مخازن نقطة البيع).
        Guid? warehouseId = null;
        if (item.ItemType == "GOODS")
        {
            if (input.WarehouseId is not { } selected || selected == Guid.Empty)
                throw new ValidationAppException("validation.required_fields");
            var warehouseOk = await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition("""
                SELECT EXISTS (SELECT 1 FROM warehouses w
                WHERE w.id = @warehouseId AND w.is_active
                  AND (NOT EXISTS (SELECT 1 FROM warehouse_branches wb
                                   WHERE wb.warehouse_id = w.id)
                       OR EXISTS (SELECT 1 FROM warehouse_branches wb
                                  WHERE wb.warehouse_id = w.id
                                    AND wb.branch_id = @branchId)))
                """, new { warehouseId = selected, branchId = input.BranchId }, tx,
                cancellationToken: ct));
            if (!warehouseOk)
                throw new ValidationAppException("validation.warehouse_not_found");
            warehouseId = selected;
            await EnsureStockAvailableAsync(connection, tx, item.Id, item.NameAr,
                selected, input.Quantity, ct);
        }

        // عداد الجهاز (0330): خلية الجهاز وخلية وحدات العداد منفصلتان عن كمية
        // الجلسة، ولا تُستنتج إحداهما من الأخرى — نفس آلية تنفيذ العميل.
        Guid? meteredAssetId = null;
        string? meteredAssetName = null;
        var meterUnits = 0m;
        if (item.IsMetered)
        {
            if (input.MeteredAssetId is not { } selectedAsset || selectedAsset == Guid.Empty)
                throw new ValidationAppException("validation.asset_meter_required");
            if (input.MeterUnits <= 0)
                throw new ValidationAppException("validation.meter_units_required");
            var asset = await connection.QuerySingleOrDefaultAsync<(Guid Id, string NameAr)>(
                new CommandDefinition("""
                SELECT id AS Id, name_ar AS NameAr FROM fixed_assets
                WHERE id = @id AND is_metered AND status = 'ACTIVE'
                  AND branch_id = @branchId
                  AND (CAST(@itemAssetId AS uuid) IS NULL OR id = @itemAssetId)
                """, new { id = selectedAsset, branchId = input.BranchId,
                    itemAssetId = item.MeteredAssetId }, tx, cancellationToken: ct));
            if (asset.Id == Guid.Empty)
                throw new ValidationAppException("validation.asset_not_metered");
            meteredAssetId = asset.Id;
            meteredAssetName = asset.NameAr;
            meterUnits = Math.Round(input.MeterUnits, 2, MidpointRounding.AwayFromZero);
            if (meterUnits <= 0)
                throw new ValidationAppException("validation.meter_units_required");
        }
        else if (input.MeteredAssetId is not null || input.MeterUnits != 0)
        {
            throw new ValidationAppException("validation.item_not_metered");
        }

        var accountId = await NeedAccountAsync(connection, tx, PostingKeys.EmployeeSessions, ct);
        var price = input.UnitPrice > 0 ? input.UnitPrice : item.DefaultPrice;
        // السعر إجباري وأكبر من صفر (وإلا قد تُسجَّل جلسة بلا قيمة على حساب الموظف).
        if (price <= 0)
            throw new ValidationAppException("validation.employee_session_price");
        var (net, tax, total) = Amounts(input.Quantity, price, item.TaxRate,
            item.PriceIncludesTax);
        // إجمالي الجلسة بعد التقريب لازم يكون أكبر من صفر: قيد اليومية يرفض أي سطر بقيمة صفر
        // (ck_journal_line_amounts) — سعر صغير جدًا × كمية يُقرَّب لصفر فلا تُنشأ جلسة بلا قيمة.
        if (total <= 0)
            throw new ValidationAppException("validation.employee_session_amount");

        var id = Guid.CreateVersion7();
        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EMPLOYEE_SESSION'::varchar, @branchId::uuid,
                                        @date::date, 'ES'::varchar, 6::smallint)
            """, new { branchId = input.BranchId, date = input.DocDate.Date }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_sessions
                (id, branch_id, shift_id, customer_id, cart_token, doc_no, session_date,
                 employee_id, employee_name, item_id, item_name, unit_id, quantity, unit_price,
                 tax_rate, price_includes_tax, net_amount, tax_amount, total_amount, account_id,
                 status, notes, created_by, warehouse_id, metered_asset_id, meter_units)
            VALUES (@id, @branchId, @shiftId, @customerId, @cartToken, @docNo, @date,
                    @employeeId, @employeeName, @itemId, @itemName, @unitId, @quantity, @price,
                    @taxRate, @priceIncludesTax, @net, @tax, @total, @accountId,
                    'draft', @notes, @userId, @warehouseId, @meteredAssetId, @meterUnits)
            """, new
        {
            id, branchId = input.BranchId, shiftId = shiftId.Value,
            customerId = input.CustomerId == Guid.Empty ? null : input.CustomerId,
            cartToken = input.CartToken == Guid.Empty ? null : input.CartToken, docNo,
            date = input.DocDate.Date, employeeId = employee.Id, employeeName = employee.NameAr,
            itemId = item.Id, itemName = item.NameAr, unitId = item.UnitId,
            quantity = input.Quantity, price, taxRate = item.TaxRate,
            priceIncludesTax = item.PriceIncludesTax, net, tax, total, accountId,
            notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes!.Trim(), userId,
            warehouseId, meteredAssetId, meterUnits
        }, tx, cancellationToken: ct));

        var entryId = await WriteEntryAsync(connection, tx, input.BranchId, shiftId.Value,
            input.DocDate.Date, docNo, id, employee.NameAr, item.NameAr, input.Quantity,
            accountId, net, tax, total, employee.Id, userId, ct);

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE employee_sessions SET journal_entry_id = @entryId WHERE id = @id",
            new { entryId, id }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);

        return new EmployeeSession
        {
            Id = id, BranchId = input.BranchId, ShiftId = shiftId,
            CustomerId = input.CustomerId, CartToken = input.CartToken, DocNo = docNo,
            SessionDate = input.DocDate.Date, EmployeeId = employee.Id,
            EmployeeName = employee.NameAr, ItemId = item.Id, ItemName = item.NameAr,
            UnitId = item.UnitId, Quantity = input.Quantity, UnitPrice = price,
            TaxRate = item.TaxRate, PriceIncludesTax = item.PriceIncludesTax,
            NetAmount = net, TaxAmount = tax, TotalAmount = total, AccountId = accountId,
            JournalEntryId = entryId, WarehouseId = warehouseId,
            MeteredAssetId = meteredAssetId, MeteredAssetName = meteredAssetName,
            MeterUnits = meterUnits,
            Status = EmployeeSessionStatuses.Draft,
            Notes = input.Notes, CreatedAt = DateTimeOffset.UtcNow
        };
    }
}

