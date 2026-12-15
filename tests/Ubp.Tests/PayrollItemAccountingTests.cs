using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// بنود المرتبات: **طبيعة البند** (إضافة/خصم) و**الحساب المربوط** من شجرة الحسابات — 0236.
/// الحساب المربوط هو ما يُبنى عليه قيد تسوية «ضمن المرتب» عند ترحيل دورة المرتبات.
/// </summary>
public sealed class PayrollItemAccountingTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollItemAccountingTests(TestDb db) => _db = db;

    [Fact]
    public async Task Item_listing_returns_nature_and_linked_account_name()
    {
        var chart = await _db.SeedAccountingAsync();
        var repo = new PayrollConfigurationRepository(_db.Factory);
        var code = "PI-" + Guid.NewGuid().ToString("N")[..8];

        var itemId = await repo.CreateItemAsync(new PayrollItem
        {
            Id = Guid.CreateVersion7(), Code = code, NameAr = "خصم سلف الموظفين",
            CategoryCode = "deduction", Nature = PayrollItemNatures.Deduction,
            AccountId = chart["2210"].Id
        });

        // القائمة تُرجع الطبيعة واسم الحساب المربوط (كانت تُفشل بخطأ «column reference id is ambiguous»).
        var item = Assert.Single((await repo.ListItemsAsync(true)).Where(i => i.Id == itemId));
        Assert.Equal(code, item.Code);
        Assert.Equal(PayrollItemNatures.Deduction, item.Nature);
        Assert.Equal(chart["2210"].Id, item.AccountId);
        Assert.False(string.IsNullOrWhiteSpace(item.AccountName));

        // تعديل لاحق لطبيعة البند وحسابه — يُتيح ربط التسويات ببنود قديمة.
        await repo.UpdateItemAccountingAsync(itemId, PayrollItemNatures.Addition,
            chart["5100"].Id, null);
        var updated = Assert.Single((await repo.ListItemsAsync(true)).Where(i => i.Id == itemId));
        Assert.Equal(PayrollItemNatures.Addition, updated.Nature);
        Assert.Equal(chart["5100"].Id, updated.AccountId);

        // طبيعة غير صحيحة تُرفض.
        await Assert.ThrowsAsync<Ubp.Core.Results.ValidationAppException>(() =>
            repo.UpdateItemAccountingAsync(itemId, "other", null, null));
    }

    [Fact]
    public async Task Default_nature_is_addition_when_not_provided()
    {
        var repo = new PayrollConfigurationRepository(_db.Factory);
        var code = "PI-" + Guid.NewGuid().ToString("N")[..8];
        var itemId = await repo.CreateItemAsync(new PayrollItem
        {
            Id = Guid.CreateVersion7(), Code = code, NameAr = "بدل انتقال",
            CategoryCode = "earning", Nature = ""
        });

        var item = Assert.Single((await repo.ListItemsAsync(true)).Where(i => i.Id == itemId));
        Assert.Equal(PayrollItemNatures.Addition, item.Nature);
        Assert.Null(item.AccountId);
    }
}
