using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تعديل بيانات جلسة موظف من «تعديل بيانات الشفت» (0280) بنفس سلوك باقي المستندات:
/// المسودة تُعدَّل في مكانها ويُعاد كتابة قيدها المسودة، والمُرحَّلة تُعدَّل بقيد فرق.
/// </summary>
public sealed partial class ShiftEditRepository
{
    private sealed class SessionEditRow
    {
        public Guid Id { get; set; }
        public Guid BranchId { get; set; }
        public Guid EmployeeId { get; set; }
        public string EmployeeName { get; set; } = "";
        public string ItemName { get; set; } = "";
        public decimal Qty { get; set; }
        public decimal Price { get; set; }
        public decimal Rate { get; set; }
        public bool IncludesTax { get; set; }
        public decimal Net { get; set; }
        public decimal Tax { get; set; }
        public decimal Total { get; set; }
        public Guid AccountId { get; set; }
        public Guid? EntryId { get; set; }
        public string? DocNo { get; set; }
        public Guid ItemId { get; set; }
        public Guid UnitId { get; set; }
        public Guid? WarehouseId { get; set; }
        public string ItemType { get; set; } = "";
        public Guid? CategoryId { get; set; }
        public decimal StockCost { get; set; }
        public bool StockPosted { get; set; }
        public Guid? MeteredAssetId { get; set; }
        public decimal MeterUnits { get; set; }
        public bool ItemIsMetered { get; set; }
        public Guid? ItemMeteredAssetId { get; set; }
        public bool MeterPosted { get; set; }
    }

    private static async Task<bool> ApplyEmployeeSessionAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ShiftLineEditInput input, Guid userId, CancellationToken ct)
    {
        var s = await connection.QuerySingleOrDefaultAsync<SessionEditRow>(new CommandDefinition("""
            SELECT es.id AS Id, es.branch_id AS BranchId, es.employee_id AS EmployeeId,
                   es.employee_name AS EmployeeName, es.item_name AS ItemName,
                   es.quantity AS Qty, es.unit_price AS Price, es.tax_rate AS Rate,
                   es.price_includes_tax AS IncludesTax, es.net_amount AS Net,
                   es.tax_amount AS Tax, es.total_amount AS Total,
                   es.account_id AS AccountId, es.journal_entry_id AS EntryId,
                   es.doc_no AS DocNo, es.item_id AS ItemId, es.unit_id AS UnitId,
                   es.warehouse_id AS WarehouseId, i.item_type AS ItemType,
                   i.category_id AS CategoryId, es.stock_cost AS StockCost,
                   (es.stock_posted_at IS NOT NULL) AS StockPosted,
                   es.metered_asset_id AS MeteredAssetId, es.meter_units AS MeterUnits,
                   i.is_metered AS ItemIsMetered,
                   i.metered_asset_id AS ItemMeteredAssetId,
                   (es.meter_posted_at IS NOT NULL) AS MeterPosted
            FROM employee_sessions es JOIN items i ON i.id = es.item_id
            WHERE es.id = @id FOR UPDATE OF es
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        if (s is null) throw new NotFoundAppException();

        var status = s.EntryId is { } existing
            ? await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT status FROM journal_entries WHERE id = @id", new { id = existing }, tx,
                cancellationToken: ct))
            : null;
        if (status is not (null or EntryStatuses.Draft or "posted"))
            throw new ValidationAppException("validation.shift_edit_locked");
        var isPosted = status == "posted";

        var employeeId = s.EmployeeId;
        var employeeName = s.EmployeeName;
        var qty = s.Qty;
        var price = s.Price;
        var meterAssetId = s.MeteredAssetId;
        var meterUnits = s.MeterUnits;
        switch (input.Field)
        {
            case "employee":
            {
                var employee = await connection.QuerySingleOrDefaultAsync<(Guid Id, string NameAr)>(
                    new CommandDefinition("""
                    SELECT id AS Id, name_ar AS NameAr FROM employees
                    WHERE id = @id AND is_active AND branch_id = @branch
                    """, new { id = GuidOrNull(input.NewValue), branch = s.BranchId }, tx,
                        cancellationToken: ct));
                if (employee.Id == Guid.Empty)
                    throw new ValidationAppException("validation.employee_not_found");
                employeeId = employee.Id;
                employeeName = employee.NameAr;
                break;
            }
            case "quantity":
                qty = Dec(input.NewValue);
                if (qty <= 0)
                    throw new ValidationAppException("validation.employee_session_quantity");
                break;
            case "unit_price":
                price = Dec(input.NewValue);
                if (price <= 0)
                    throw new ValidationAppException("validation.employee_session_price");
                break;
            case "meter_asset":
                if (!s.ItemIsMetered)
                    throw new ValidationAppException("validation.item_not_metered");
                meterAssetId = GuidOrNull(input.NewValue)
                    ?? throw new ValidationAppException("validation.asset_meter_required");
                break;
            case "meter_units":
                if (!s.ItemIsMetered || s.MeteredAssetId is null)
                    throw new ValidationAppException("validation.item_not_metered");
                meterUnits = Math.Round(Dec(input.NewValue), 2,
                    MidpointRounding.AwayFromZero);
                if (meterUnits <= 0)
                    throw new ValidationAppException("validation.meter_units_required");
                break;
            default:
                throw new ValidationAppException("validation.review_field_not_editable");
        }

        // جلسة منتج مسودة: الخصم لم يحدث بعد، فزيادة الكمية تتطلب رصيدًا متاحًا
        // للكمية الجديدة كلها إن كانت سياسة المخزون السالب تمنع السالب — 0282.
        if (!isPosted && s.ItemType == "GOODS" && s.WarehouseId is { } draftWarehouse &&
            qty > s.Qty)
            await EmployeeSessionRepository.EnsureStockAvailableAsync(connection, tx,
                s.ItemId, s.ItemName, draftWarehouse, qty, ct);

        // الجهاز الجديد لازم يكون جهاز عداد نشطاً في فرع الشفت ومرتبطاً بالصنف.
        if (meterAssetId is { } chosenAsset && chosenAsset != s.MeteredAssetId)
        {
            var assetOk = await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition("""
                SELECT EXISTS (SELECT 1 FROM fixed_assets
                WHERE id = @id AND is_metered AND status = 'ACTIVE'
                  AND branch_id = @branchId
                  AND (CAST(@itemAssetId AS uuid) IS NULL OR id = @itemAssetId))
                """, new { id = chosenAsset, branchId = s.BranchId,
                    itemAssetId = s.ItemMeteredAssetId }, tx, cancellationToken: ct));
            if (!assetOk)
                throw new ValidationAppException("validation.asset_not_metered");
        }

        var (net, tax, total) = EmployeeSessionRepository.Amounts(qty, price, s.Rate,
            s.IncludesTax);
        // نفس حارس الإنشاء: لا سطر بقيمة صفر في قيد اليومية (ck_journal_line_amounts).
        if (total <= 0)
            throw new ValidationAppException("validation.employee_session_amount");
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_sessions
            SET employee_id = @employeeId, employee_name = @employeeName, quantity = @qty,
                unit_price = @price, net_amount = @net, tax_amount = @tax,
                total_amount = @total, metered_asset_id = @meterAssetId,
                meter_units = @meterUnits, updated_by = @userId, updated_at = now()
            WHERE id = @id
            """, new { employeeId, employeeName, qty, price, net, tax, total,
                meterAssetId, meterUnits, userId,
                id = input.DocId }, tx, cancellationToken: ct));

        // جلسة مرحّلة العداد: فرق الوحدات/الجهاز يطبق فوراً بقراءات موقعة،
        // والمسودة تكتفي بتحديث القيم فيدخل مستهلك التقرير الجديد (0330).
        if (s.MeterPosted && (meterAssetId != s.MeteredAssetId ||
                              meterUnits != s.MeterUnits))
            await EmployeeSessionRepository.ApplyPostedMeterChangeAsync(connection, tx,
                s.Id, s.MeteredAssetId, s.MeterUnits, meterAssetId, meterUnits,
                s.DocNo, employeeName, userId, ct);

        if (s.EntryId is not { } entryId) return true;

        if (!isPosted)
        {
            await RewriteSessionEntryAsync(connection, tx, entryId, s, employeeId, employeeName,
                qty, net, tax, total, ct);
            return true;
        }

        // المُرحَّل: قيد فرق بالصافي والضريبة (موجب/سالب) — لا يُعدَّل القيد المُرحَّل نفسه.
        var deltaNet = Math.Round(net - s.Net, 2, MidpointRounding.AwayFromZero);
        var deltaTax = Math.Round(tax - s.Tax, 2, MidpointRounding.AwayFromZero);
        // فرق مخزون الكمية لجلسة منتج مُرحَّلة ومخصومة: صرف للزيادة ووارد للنقص — 0282.
        if (s.ItemType == "GOODS" && s.StockPosted && s.WarehouseId is { } warehouse &&
            qty != s.Qty)
            await EmployeeSessionRepository.PostStockDeltaCoreAsync(connection, tx, s.Id,
                s.BranchId, warehouse, s.ItemId, s.UnitId, s.CategoryId, s.DocNo,
                qty - s.Qty, s.Qty > 0 ? s.StockCost / s.Qty : 0, userId, ct);
        if (deltaNet == 0 && deltaTax == 0) return true;
        await PostSessionDifferenceAsync(connection, tx, s, employeeId, deltaNet, deltaTax,
            userId, ct);
        return true;
    }
}
