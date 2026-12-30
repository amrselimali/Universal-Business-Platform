using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0378 — حساب جارٍ لكل فرع مربوط في إعدادات الفرع: يُحفظ ويُقرأ مع الفرع،
/// وحساب واحد لا يخدم فرعين، والحساب المجمّع مرفوض، والفرع بلا ربط فارغ كما كان.
/// </summary>
public sealed class BranchCurrentAccountTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public BranchCurrentAccountTests(TestDb db) => _db = db;

    [Fact]
    public async Task Current_account_links_per_branch_and_rejects_sharing()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var service = _db.BranchService();

        // فرع بلا ربط: فارغ كما كان قبل 0378.
        var plain = await service.CreateAsync(actor,
            new BranchInput { Code = "CA-B-0", NameAr = "فرع بلا جارٍ" });
        Assert.Null(plain.CurrentAccountId);

        // ربط حساب جارٍ عند الإنشاء يظهر في قراءة الفرع وقوائمه.
        var first = await service.CreateAsync(actor, new BranchInput
        {
            Code = "CA-B-1", NameAr = "فرع أول",
            CurrentAccountId = chart["1130"].Id
        });
        Assert.Equal(chart["1130"].Id, first.CurrentAccountId);
        var read = await _db.BranchRepo.GetAsync(first.Id);
        Assert.Equal(chart["1130"].Id, read!.CurrentAccountId);
        var found = await _db.BranchRepo.FindByCurrentAccountAsync(chart["1130"].Id);
        Assert.Equal(first.Id, found!.Id);

        // نفس الحساب لفرع ثانٍ مرفوض برسالة واضحة.
        var sharing = await Assert.ThrowsAsync<ValidationAppException>(async () =>
            await service.CreateAsync(actor, new BranchInput
            {
                Code = "CA-B-2", NameAr = "فرع ثانٍ",
                CurrentAccountId = chart["1130"].Id
            }));
        Assert.Equal("validation.branch_current_account_in_use", sharing.Code);

        // حساب مجمّع غير قابل للترحيل مرفوض.
        var group = chart.Values.First(a => a.IsGroup);
        var grouped = await Assert.ThrowsAsync<ValidationAppException>(async () =>
            await service.CreateAsync(actor, new BranchInput
            {
                Code = "CA-B-3", NameAr = "فرع ثالث",
                CurrentAccountId = group.Id
            }));
        Assert.Equal("validation.account_not_postable", grouped.Code);

        // تعديل الفرع نفسه بنفس حسابه مقبول، وفك الربط يفرّغه.
        var kept = await service.UpdateAsync(actor, first.Id, first.Version, new BranchInput
        {
            Code = first.Code, NameAr = first.NameAr,
            CurrentAccountId = chart["1130"].Id
        });
        Assert.Equal(chart["1130"].Id, kept.CurrentAccountId);
        var unlinked = await service.UpdateAsync(actor, kept.Id, kept.Version, new BranchInput
        {
            Code = kept.Code, NameAr = kept.NameAr
        });
        Assert.Null(unlinked.CurrentAccountId);
    }
}
