using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// ربط المستخدم بالشاشات حسب الفرع والمخزن المصرح به: قوائم الاختيار (أصناف/مخازن/
/// خزائن/طرق دفع/حسابات/مراكز تكلفة) لا تطلب صلاحية شاشة أخرى، وتُقيَّد بالمصرح فقط.
/// </summary>
public sealed class LookupScopeTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    private readonly LookupService _lookup;

    public LookupScopeTests(TestDb db)
    {
        _db = db;
        _lookup = new LookupService(db.PartnerRepo, db.ItemRepo, db.WarehouseRepo,
            db.ItemCategoryRepo, db.TreasuryRepo, db.AccountRepo, db.CostCenterRepo);
    }

    private static ActorContext ReceptionActor(Guid branch, Guid[]? warehouses = null) => new()
    {
        UserId = Guid.NewGuid(), Username = "reception", IsAdmin = false,
        CurrentBranchId = branch, AllowedBranchIds = new[] { branch }, TraceId = "test"
    };

    [Fact]
    public async Task Warehouses_are_limited_to_the_user_assigned_warehouse()
    {
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("LK-B-1", "فرع استقبال 1");
        var linked = await _db.CreateWarehouseAsync("LK-W-1", "مخزن مربوط", branch);
        await _db.CreateWarehouseAsync("LK-W-2", "مخزن غير مربوط", branch);

        var userId = await _db.UserRepo.CreateAsync(new UserInput
        {
            Username = "recv-" + Guid.NewGuid().ToString("N")[..8], Name = "استقبال",
            Password = "P@ssw0rd!2026", IsActive = true, BranchIds = new List<Guid> { branch },
            DefaultBranchId = branch, WarehouseIds = new List<Guid> { linked }
        }, "hash");

        // لا يملك أي صلاحية شاشات، ومع ذلك يرى مخزنه المصرح به فقط.
        var actor = new ActorContext
        {
            UserId = userId, Username = "recv", IsAdmin = false, CurrentBranchId = branch,
            AllowedBranchIds = new[] { branch }, TraceId = "test"
        };

        var warehouses = await _lookup.WarehousesAsync(actor);
        Assert.Contains(warehouses, w => w.Id == linked);
        Assert.DoesNotContain(warehouses, w => w.Code == "LK-W-2");
    }

    [Fact]
    public async Task Items_treasuries_and_methods_are_available_without_other_screen_permissions()
    {
        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("LK-B-2", "فرع استقبال 2");
        var item = await _db.CreateItemAsync("LK-IT-1", "خدمة استقبال");

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "LK-T-1", NameAr = "خزينة استقبال",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, admin.UserId);
        await _db.TreasuryRepo.CreateMethodAsync(Guid.CreateVersion7(), new TreasuryMethodInput
        {
            TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي",
            MethodType = PaymentMethodTypes.Cash
        }, admin.UserId);

        var actor = ReceptionActor(branch);

        var items = await _lookup.ItemsAsync(actor, "LK-IT-1", 50, true);
        Assert.Contains(items, i => i.Id == item.Id);

        var treasuries = await _lookup.TreasuriesAsync(actor, branch);
        Assert.Contains(treasuries, t => t.Id == treasuryId);

        var methods = await _lookup.TreasuryMethodsAsync(actor, branch);
        Assert.Contains(methods, m => m.TreasuryId == treasuryId);

        var accounts = await _lookup.PostableAccountsAsync(actor);
        Assert.NotEmpty(accounts);
    }

    /// <summary>
    /// الخزائن مخصّصة لكل فرع (treasuries.branch_id إلزامي)، بخلاف الأصناف التي
    /// تُعرَّف على مستوى الشركة؛ لذلك فرع بلا خزينة نشطة لا يعرض خزائن فرع آخر.
    /// </summary>
    [Fact]
    public async Task Treasuries_are_scoped_to_the_selected_branch_only()
    {
        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branchA = await _db.CreateBranchAsync("LK-TB-A", "فرع خزينة أ");
        var branchB = await _db.CreateBranchAsync("LK-TB-B", "فرع خزينة ب");
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branchA, Code = "LK-TB-1", NameAr = "خزينة فرع أ",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, admin.UserId);

        var actor = new ActorContext
        {
            UserId = Guid.NewGuid(), Username = "two-branches", IsAdmin = false,
            CurrentBranchId = branchB,
            AllowedBranchIds = new[] { branchA, branchB },
            AllBranchIds = new[] { branchA, branchB }, TraceId = "test"
        };

        Assert.Empty(await _lookup.TreasuriesAsync(actor, branchB));
        Assert.Contains(await _lookup.TreasuriesAsync(actor, branchA),
            t => t.Id == treasuryId);
    }

    /// <summary>
    /// خلية «العميل المحوَّل منه» في تحويل الخدمات تبدأ بالعميل المحدد في الفاتورة:
    /// القوائم القصيرة (حتى 25 سطرًا) لا تكفي لإرجاعه لو كان خارج الصفحة الأولى،
    /// لذلك تُجلب القيمة المسبقة بمعرّفها منفردةً.
    /// </summary>
    [Fact]
    public async Task Partner_can_be_fetched_by_id_even_when_beyond_the_short_lookup_page()
    {
        var branch = await _db.CreateBranchAsync("LK-C-B1", "فرع عميل التحويل");
        var target = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        {
            Code = "LK-C-TARGET", NameAr = "عميل الفاتورة المحوَّل منه", Phone = "01000000001"
        });
        for (var i = 0; i < 30; i++)
        {
            await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
            {
                Code = $"LK-C-FILL-{i:00}", NameAr = $"عميل تعبئة {i:00}"
            });
        }

        var actor = ReceptionActor(branch);
        var page = await _lookup.PartnersAsync(actor, PartnerKind.Customer, "LK-C-");
        Assert.DoesNotContain(page, p => p.Id == target.Id);

        var single = await _lookup.PartnerAsync(actor, PartnerKind.Customer, target.Id);
        Assert.NotNull(single);
        Assert.Equal("LK-C-TARGET", single!.Code);
        Assert.Equal("عميل الفاتورة المحوَّل منه", single.NameAr);
        Assert.Equal("01000000001", single.Phone);

        Assert.Null(await _lookup.PartnerAsync(actor, PartnerKind.Customer, Guid.Empty));
    }
}
