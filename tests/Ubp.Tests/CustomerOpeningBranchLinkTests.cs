using System.Reflection;
using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0343: العميل الجديد برصيد افتتاحي يُربط بفروعه داخل معاملة إنشائه،
/// وهجرة الإصلاح تضيف رابط الفرع الأساسي الناقص لعميل قائم مثل نورهان.
/// </summary>
public sealed class CustomerOpeningBranchLinkTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public CustomerOpeningBranchLinkTests(TestDb db) => _db = db;

    [Fact]
    public async Task Opening_balance_customer_is_searchable_in_customers_appointment_and_pos()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var admin = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("OBL-" + suffix, "فرع ربط الافتتاحي " + suffix);
        var extra = await _db.CreateBranchAsync("OBX-" + suffix, "فرع إضافي " + suffix);
        await _db.CreateWarehouseAsync("OBW-" + suffix, "مخزن ربط الافتتاحي " + suffix, branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "OBU" + suffix, NameAr = "وحدة ربط الافتتاحي " + suffix });
        var category = await _db.PartnerRepo.CreateCategoryAsync(PartnerKind.Customer,
            new PartnerCategoryInput { Code = "OBC-" + suffix, NameAr = "تصنيف " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "OBS" + suffix, NameAr = "خدمة ربط الافتتاحي " + suffix,
            ItemType = "SERVICE", BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var name = "عميلة رصيد افتتاحي " + suffix;
        var phone = "010" + Guid.NewGuid().ToString("N")[..8];
        var input = new PartnerInput
        {
            NameAr = name, CategoryId = category.Id, ScopeType = "BRANCH",
            BranchId = branch, BranchIds = new List<Guid> { extra },
            Phone = phone, WhatsAppPhone = phone
        };
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 1, UnitPrice = 100, PaidAmount = 100 });

        var customer = await _db.Partners().CreateAsync(admin, PartnerKind.Customer, input);

        Assert.Contains(branch, customer.BranchIds);
        Assert.Contains(extra, customer.BranchIds);

        // شاشة العملاء بفلتر فرعها.
        var customers = await _db.Partners().ListAsync(admin, PartnerKind.Customer,
            new PageRequest { PageSize = 25, Search = name }, null, new[] { branch });
        Assert.Contains(customers.Items, p => p.Id == customer.Id);

        // بحث حجز الموعد ونقطة البيع: نفس Lookup.PartnersAsync بفرع الشاشة،
        // بمستخدم مصرح له بهذا الفرع فقط.
        var branchActor = new ActorContext
        {
            UserId = admin.UserId, Username = admin.Username, IsAdmin = false,
            IsSuperAdmin = false, Language = "ar",
            AllowedBranchIds = new[] { branch }, CurrentBranchId = branch,
            TraceId = "opening-branch-link-test"
        };
        var lookup = await _db.LookupService().PartnersAsync(
            branchActor, PartnerKind.Customer, name, branchId: branch);
        Assert.Contains(lookup, p => p.Id == customer.Id);
    }

    [Fact]
    public async Task Repair_migration_links_missing_customer_without_duplicates_or_company_scope()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var branch = await _db.CreateBranchAsync("OBR-" + suffix, "فرع إصلاح الرابط " + suffix);
        await using var connection = await _db.Factory.OpenAsync();

        async Task<Guid> InsertCustomerAsync(string code, string scope, Guid? customerBranch)
            => await connection.ExecuteScalarAsync<Guid>("""
                INSERT INTO customers (code, name_ar, scope_type, branch_id, phone, whatsapp_phone)
                VALUES (@code, @code, @scope, @customerBranch, @code, @code) RETURNING id
                """, new { code, scope, customerBranch });

        // عميلة ناقصة الرابط مثل نورهان، وعميلة مربوطة أصلاً، وعميلة شركة.
        var missing = await InsertCustomerAsync("OBR-M" + suffix, "BRANCH", branch);
        var linked = await InsertCustomerAsync("OBR-L" + suffix, "BRANCH", branch);
        var company = await InsertCustomerAsync("OBR-C" + suffix, "COMPANY", null);
        await connection.ExecuteAsync("""
            INSERT INTO customer_branches (customer_id, branch_id) VALUES (@linked, @branch)
            """, new { linked, branch });

        var script = ReadMigration("0343_customer_branch_link_repair.sql");
        await connection.ExecuteAsync(script);
        await connection.ExecuteAsync(script);

        async Task<int> LinksAsync(Guid customerId)
            => await connection.ExecuteScalarAsync<int>("""
                SELECT count(*)::int FROM customer_branches
                WHERE customer_id = @customerId AND branch_id = @branch
                """, new { customerId, branch });

        Assert.Equal(1, await LinksAsync(missing));
        Assert.Equal(1, await LinksAsync(linked));
        Assert.Equal(0, await LinksAsync(company));
    }

    private static string ReadMigration(string fileName)
    {
        var assembly = typeof(Ubp.Infrastructure.Repositories.PartnerRepository).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Embedded migration '{fileName}' was not found.");
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
