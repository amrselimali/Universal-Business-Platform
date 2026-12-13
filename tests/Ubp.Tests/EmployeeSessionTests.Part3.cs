using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// منتجات جلسات الموظفين مع خصم المخزون (0282): البحث يشمل المنتج والخدمة،
/// والخصم من مخزن نقطة البيع المختار عند اعتماد مراجعة الشفت فقط.
/// </summary>
public sealed partial class EmployeeSessionTests
{
    private async Task<Item> CreateProductAsync(string suffix, Guid? branchId = null,
        bool isActive = true, string? nameAr = null)
    {
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "ES-PU-" + suffix, NameAr = "وحدة منتج " + suffix });
        return await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "ES-P-" + suffix, NameAr = nameAr ?? "منتج جلسة " + suffix,
            BranchId = branchId, BaseUnitId = unit.Id, ItemType = "GOODS",
            DefaultPrice = 150m, IsActive = isActive,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
    }

    private async Task<EmployeeSession> CreateProductSessionAsync(Fixture f, Item product,
        Guid warehouseId, decimal quantity = 2, decimal price = 150m)
    {
        var actor = await _db.AdminActorAsync();
        return await _db.EmployeeSessions().CreateAsync(actor, new EmployeeSessionInput
        {
            BranchId = f.Branch, EmployeeId = f.EmployeeId, ItemId = product.Id,
            Quantity = quantity, UnitPrice = price, DocDate = DateTime.Today,
            CartToken = Guid.CreateVersion7(), WarehouseId = warehouseId
        });
    }

    [Fact]
    public async Task Employee_session_search_includes_goods_and_services_in_branch_scope()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("11");
        var product = await CreateProductAsync("11");
        await CreateProductAsync("11X", isActive: false, nameAr: "منتج جلسة موقوف 11");
        var otherBranch = await _db.CreateBranchAsync("ES-B-11O", "فرع آخر 11");
        await CreateProductAsync("11O", branchId: otherBranch, nameAr: "منتج جلسة فرع آخر 11");

        var options = await _db.LookupService().EmployeeSessionItemsAsync(actor, "جلسة", 50,
            f.Branch);
        Assert.Contains(options, o => o.Id == product.Id && o.ItemType == "GOODS");
        Assert.Contains(options, o => o.Id == f.ServiceId && o.ItemType == "SERVICE");
        Assert.DoesNotContain(options, o => o.NameAr.Contains("موقوف"));
        Assert.DoesNotContain(options, o => o.NameAr.Contains("فرع آخر"));

        // بحث الخدمات العام (أرصدة/حجوزات) يبقى خدمات فقط كما هو.
        var servicesOnly = await _db.LookupService().ServiceItemsAsync(actor, "جلسة", 50,
            f.Branch);
        Assert.DoesNotContain(servicesOnly, o => o.Id == product.Id);
    }

    [Fact]
    public async Task Product_session_deducts_stock_and_cost_only_on_shift_review()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("12");
        var product = await CreateProductAsync("12");
        var warehouse = await _db.CreateWarehouseAsync("ES-W-12", "مخزن جلسات 12", f.Branch);
        await _db.PostReceiptAsync(product, f.Branch, warehouse, quantity: 10, cost: 40m);

        var session = await CreateProductSessionAsync(f, product, warehouse, quantity: 2);
        Assert.Equal(warehouse, session.WarehouseId);
        // مسودة: لا خصم مخزون ولا قيد في الأستاذ قبل اعتماد المراجعة.
        Assert.Equal(10m, await _db.OnHandAsync(product.Id, warehouse));
        Assert.Equal(0m, await GlDebitAsync(f.Chart["1150"].Id, f.Branch));

        await CloseShiftAsync(f);
        Assert.Equal(10m, await _db.OnHandAsync(product.Id, warehouse));

        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);
        Assert.Equal(8m, await _db.OnHandAsync(product.Id, warehouse));
        Assert.Equal(300m, await GlDebitAsync(f.Chart["1150"].Id, f.Branch));

        var updated = await _db.EmployeeSessionRepo.GetAsync(session.Id);
        Assert.NotNull(updated!.StockDocumentId);
        Assert.Equal(80m, updated.StockCost);
        // قيد تكلفة مُرحَّل: مدين تكلفة المخزون الافتراضية 5100 بقيمة 2 × 40.
        Assert.Equal(80m, await GlDebitAsync(f.Chart["5100"].Id, f.Branch));
    }

    [Fact]
    public async Task Deleting_draft_product_session_keeps_stock_untouched()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("13");
        var product = await CreateProductAsync("13");
        var warehouse = await _db.CreateWarehouseAsync("ES-W-13", "مخزن جلسات 13", f.Branch);
        await _db.PostReceiptAsync(product, f.Branch, warehouse, quantity: 5, cost: 30m);
        var session = await CreateProductSessionAsync(f, product, warehouse, quantity: 2);

        var result = await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = f.ShiftId, EntityType = "employee_session", DocId = session.Id,
            LineId = session.Id
        });
        Assert.True(result.Deleted);
        Assert.Null(await _db.EmployeeSessionRepo.GetAsync(session.Id));
        Assert.Equal(5m, await _db.OnHandAsync(product.Id, warehouse));
    }

    [Fact]
    public async Task Posted_product_session_quantity_edit_moves_stock_both_ways()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("14");
        var product = await CreateProductAsync("14");
        var warehouse = await _db.CreateWarehouseAsync("ES-W-14", "مخزن جلسات 14", f.Branch);
        await _db.PostReceiptAsync(product, f.Branch, warehouse, quantity: 10, cost: 40m);
        var session = await CreateProductSessionAsync(f, product, warehouse, quantity: 4);
        await CloseShiftAsync(f);
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);
        Assert.Equal(6m, await _db.OnHandAsync(product.Id, warehouse));

        // إعادة الفتح لا تعكس المخزون، ونقص الكمية يعيد الفرق للمخزن.
        await _db.TreasuryService().ReopenShiftAsync(actor, f.ShiftId, "تصحيح كمية");
        Assert.Equal(6m, await _db.OnHandAsync(product.Id, warehouse));
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "employee_session", DocId = session.Id,
            LineId = session.Id, Field = "quantity", NewValue = "3"
        });
        Assert.Equal(7m, await _db.OnHandAsync(product.Id, warehouse));
        Assert.Equal(120m, (await _db.EmployeeSessionRepo.GetAsync(session.Id))!.StockCost);

        // زيادة الكمية تصرف الفرق من نفس المخزن (جلسة ثانية: قيد فرق واحد لكل مستند
        // مُرحَّل هو نمط النظام القائم في تعديل الشفت).
        await CloseShiftAsync(f);
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);
        var f2 = await SetupAsync("17");
        var product2 = await CreateProductAsync("17");
        var warehouse2 = await _db.CreateWarehouseAsync("ES-W-17", "مخزن جلسات 17",
            f2.Branch);
        await _db.PostReceiptAsync(product2, f2.Branch, warehouse2, quantity: 10, cost: 40m);
        var session2 = await CreateProductSessionAsync(f2, product2, warehouse2, quantity: 3);
        await CloseShiftAsync(f2);
        await _db.TreasuryService().ReviewShiftAsync(actor, f2.ShiftId);
        Assert.Equal(7m, await _db.OnHandAsync(product2.Id, warehouse2));
        await _db.TreasuryService().ReopenShiftAsync(actor, f2.ShiftId, "تصحيح كمية");
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f2.ShiftId, EntityType = "employee_session", DocId = session2.Id,
            LineId = session2.Id, Field = "quantity", NewValue = "5"
        });
        Assert.Equal(5m, await _db.OnHandAsync(product2.Id, warehouse2));
        Assert.Equal(200m, (await _db.EmployeeSessionRepo.GetAsync(session2.Id))!.StockCost);
    }

    [Fact]
    public async Task Service_session_has_no_stock_movement_on_review()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("15");
        var session = await CreateSessionAsync(f, quantity: 2);
        await CloseShiftAsync(f);
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);

        var updated = await _db.EmployeeSessionRepo.GetAsync(session.Id);
        Assert.Null(updated!.WarehouseId);
        Assert.Null(updated.StockDocumentId);
        Assert.Equal(0m, updated.StockCost);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var costEntries = await connection.ExecuteScalarAsync<int>("""
            SELECT count(*)::int FROM journal_entries
            WHERE branch_id = @branchId
              AND reference = (SELECT doc_no FROM employee_sessions WHERE id = @id)
              AND description LIKE 'تكلفة جلسة%'
            """, new { id = session.Id, branchId = f.Branch });
        Assert.Equal(0, costEntries);
    }

    [Fact]
    public async Task Product_session_without_stock_follows_negative_stock_setting()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("16");
        var product = await CreateProductAsync("16");
        var warehouse = await _db.CreateWarehouseAsync("ES-W-16", "مخزن جلسات 16", f.Branch);

        // السياسة الافتراضية تمنع السالب: التسجيل نفسه يُرفض بلا رصيد متاح.
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            CreateProductSessionAsync(f, product, warehouse, quantity: 2));
        Assert.Equal("validation.stock_not_available_detail", ex.Code);

        // مع السماح بالسالب: يُسجَّل ويُخصم عند الاعتماد حتى تحت الصفر.
        var settings = _db.Settings();
        var current = (await settings.GetAsync()).Clone();
        current.AllowNegativeStock = true;
        await settings.UpdateAsync(actor, current);
        try
        {
            await CreateProductSessionAsync(f, product, warehouse, quantity: 2);
            await CloseShiftAsync(f);
            await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);
            Assert.Equal(-2m, await _db.OnHandAsync(product.Id, warehouse));
        }
        finally
        {
            var reloaded = (await settings.GetAsync()).Clone();
            reloaded.AllowNegativeStock = false;
            await settings.UpdateAsync(actor, reloaded);
        }
    }
}
