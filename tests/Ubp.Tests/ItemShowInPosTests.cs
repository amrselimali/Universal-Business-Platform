using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// خيار «يظهر في نقطة البيع» لكل صنف (0332): الافتراضي مفعّل، والمطفي
/// يختفي من قائمة نقطة البيع وحدها ويبقى في الخدمات وجلسات الموظفين،
/// وبيعه من نقطة البيع بمعرف مباشر يُرفض.
/// </summary>
public sealed class ItemShowInPosTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ItemShowInPosTests(TestDb db) => _db = db;

    [Fact]
    public async Task HiddenItemLeavesPosListOnlyAndCannotBeSoldFromPos()
    {
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "SIP-U", NameAr = "جلسة ظهور" });
        var visible = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "SIP-V", NameAr = "خدمة ظاهرة بنقطة البيع", BaseUnitId = unit.Id,
            ItemType = "SERVICE", DefaultPrice = 100m,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var hidden = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "SIP-H", NameAr = "خدمة مخفية من نقطة البيع", BaseUnitId = unit.Id,
            ItemType = "SERVICE", DefaultPrice = 100m, ShowInPos = false,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });

        // الافتراضي مفعّل للجديد، والمطفي محفوظ كما هو عند القراءة.
        Assert.True(visible.ShowInPos);
        Assert.False((await _db.ItemRepo.GetAsync(hidden.Id))!.ShowInPos);

        // قائمة نقطة البيع: الظاهر حاضر والمطفي غائب، حتى بالبحث باسمه.
        var pos = await _db.ItemRepo.ListOptionsAsync("نقطة البيع", 500, true,
            posVisibleOnly: true);
        Assert.Contains(pos, i => i.Id == visible.Id);
        Assert.DoesNotContain(pos, i => i.Id == hidden.Id);

        // باقي القوائم كما هي: البيع العام والخدمات وجلسات الموظفين.
        var sellable = await _db.ItemRepo.ListOptionsAsync("مخفية", 500, true);
        Assert.Contains(sellable, i => i.Id == hidden.Id);
        var services = await _db.ItemRepo.ListServiceOptionsAsync("مخفية", 500);
        Assert.Contains(services, i => i.Id == hidden.Id);
        var sessions = await _db.ItemRepo.ListEmployeeSessionOptionsAsync("مخفية", 500);
        Assert.Contains(sessions, i => i.Id == hidden.Id);

        // بيع المطفي من نقطة البيع بمعرف مباشر يُرفض قبل أي إنشاء.
        var actor = await _db.AdminActorAsync();
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.PosRepo.CheckoutAsync(new PosCheckoutInput
            {
                BranchId = Guid.CreateVersion7(), CustomerId = Guid.CreateVersion7(),
                WarehouseId = Guid.CreateVersion7(),
                Lines =
                {
                    new PosLineInput
                    {
                        ItemId = hidden.Id, UnitId = unit.Id, Quantity = 1, UnitPrice = 100m
                    }
                }
            }, actor.UserId, reserveStock: false, allowNegative: true));
        Assert.Equal("validation.item_not_in_pos", ex.Code);
    }
}
