using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// خلية تغيير عميلة عملية التنفيذ المباشر داخل «تعديل بيانات الشفت»:
/// تظهر لسطر التنفيذ المباشر وحده ببحث العميلة، والحفظ بعميلة مختلفة
/// يُرفض صراحة حتى يكتمل نقل العملية كلها في الزيادة التالية.
/// </summary>
public sealed class ShiftEditCustomerCellTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public ShiftEditCustomerCellTests(TestDb db) => _db = db;

    [Fact]
    public async Task Direct_execution_line_carries_the_customer_cell()
    {
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("SEC-B1", "فرع خلية العميلة");
        var warehouse = await _db.CreateWarehouseAsync("SEC-W1", "مخزن خلية العميلة", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "SEC-U1", NameAr = "وحدة خلية العميلة" });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "SEC-IT1", NameAr = "صنف تنفيذ مباشر", ItemType = "SERVICE",
            ExecutionMode = ItemExecutionModes.Direct, BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var wrong = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "SEC-C1", NameAr = "العميلة الأولى" });
        var correct = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "SEC-C2", NameAr = "العميلة الصحيحة" });
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        // عملية بيع تنفيذ مباشر من نقطة البيع كما في حالة صاحب المشروع.
        await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = branch, CustomerId = wrong.Id, WarehouseId = warehouse,
            DocDate = DateTime.Today,
            Lines =
            {
                new PosLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, Quantity = 1, UnitPrice = 100
                }
            }
        });

        var editable = Assert.Single(await _db.ShiftEdit().ListAsync(actor, shift.Id),
            l => l.EntityType == "booking_execution");
        Assert.True(editable.IsDirectExecution);
        Assert.Equal(wrong.Id, editable.PartyId);
        Assert.Contains("customer", editable.Fields);

        // نفس العميلة: لا تغيير ولا رفض.
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = shift.Id, EntityType = "booking_execution", DocId = editable.DocId,
            LineId = editable.LineId, Field = "customer", NewValue = wrong.Id.ToString()
        });

        // عميلة مختلفة مؤهلة: يُرفض صراحة حتى يكتمل نقل العملية كلها،
        // فلا يتحرك الحجز وحده ويبقى الإيصال والقيود باسم الأولى.
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
            {
                ShiftId = shift.Id, EntityType = "booking_execution", DocId = editable.DocId,
                LineId = editable.LineId, Field = "customer", NewValue = correct.Id.ToString()
            }));
        Assert.Equal("validation.shift_edit_customer_transfer_pending", ex.Code);
    }
}
