using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حذف عملية تنفيذ مباشر مكررة بتحصيلها من «تعديل بيانات الشفت»:
/// عكس التنفيذ والتحصيل وإلغاء الحجز المكرر ومستحقه في معاملة واحدة.
/// </summary>
public sealed class ShiftEditDeleteOperationTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public ShiftEditDeleteOperationTests(TestDb db) => _db = db;

    [Fact]
    public async Task Approved_duplicate_operation_deleted_with_collection()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("SDO1-B", "فرع حذف العملية");
        var warehouse = await _db.CreateWarehouseAsync("SDO1-W", "مخزن حذف العملية", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "SDO1-U", NameAr = "وحدة حذف العملية" });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "SDO1-IT", NameAr = "كفر مباعد", ItemType = "SERVICE",
            ExecutionMode = ItemExecutionModes.Direct, BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "SDO1-C", NameAr = "دعاء شريف" });
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "SDO1-T", NameAr = "خزينة حذف العملية",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var cash = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(cash, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = branch, CustomerId = customer.Id, WarehouseId = warehouse,
            DocDate = DateTime.Today,
            Lines =
            {
                new PosLineInput
                { ItemId = item.Id, UnitId = item.BaseUnitId, Quantity = 1, UnitPrice = 100 }
            },
            Payments =
            {
                new PosPaymentInput
                { TreasuryId = treasuryId, TreasuryMethodId = cash, Amount = 100 }
            }
        });
        var editable = Assert.Single(await _db.ShiftEdit().ListAsync(actor, shift.Id),
            l => l.EntityType == "booking_execution");
        Assert.True(editable.IsDirectExecution);
        Assert.True(editable.CanDelete);
        await shifts.CloseShiftAsync(actor, shift.Id);
        await shifts.ReviewShiftAsync(actor, shift.Id);
        var next = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });

        await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = shift.Id, EntityType = "booking_execution",
            DocId = editable.DocId, LineId = editable.LineId
        });

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        // التنفيذ معكوس والحجز ملغى والإيصال معكوس بلا تخصيص.
        Assert.True(await connection.ExecuteScalarAsync<bool>(
            "SELECT is_reversed FROM booking_executions WHERE id = @id",
            new { id = editable.DocId }));
        Assert.Equal("cancelled", await connection.ExecuteScalarAsync<string>("""
            SELECT b.status FROM bookings b
            JOIN booking_executions be ON be.booking_id = b.id WHERE be.id = @id
            """, new { id = editable.DocId }));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM booking_payments bp
            JOIN booking_executions be ON be.booking_id = bp.booking_id
            WHERE be.id = @id
            """, new { id = editable.DocId }));
        Assert.True(await connection.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM vouchers v
                           WHERE v.receipt_type = 'REVERSAL' AND v.total_amount = -100)
            """));
        // باعتماد الشفت الحالي يصفّر صافي العميلة: لا إيراد ولا تحصيل مكرر.
        await shifts.CloseShiftAsync(actor, next.Id);
        await shifts.ReviewShiftAsync(actor, next.Id);
        Assert.Equal(0m, await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.debit - l.credit), 0) FROM journal_entry_lines l
            JOIN journal_entries je ON je.id = l.entry_id AND je.status = 'posted'
            WHERE l.customer_id = @id
            """, new { id = customer.Id }));
    }
}
