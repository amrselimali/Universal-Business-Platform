using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// منفذ غير مسدد مخفي في الرصيد الافتتاحي: المستحق قد يتجاوز إجمالي قيمة
/// الكمية المتبقية (تنفيذ قبل النظام لم يُسدد)، والفرق يُشتق ويُخزن مخفيًا
/// مثل المسدد، ويدخل معادلة المستحق والتحصيل دون خلية ظاهرة — 0353.
/// </summary>
public sealed class OpeningExecutedDueTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public OpeningExecutedDueTests(TestDb db) => _db = db;

    private static string Unique() => Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    [Fact]
    public void Derivation_splits_due_into_paid_or_executed_due()
    {
        // حالة العميلة: 7838 × 0.35 = 2743.30 والمستحق 3000.
        Assert.Null(PartnerOpeningBalanceRules.ValidateDueLine(7838, 0.35m, 3000));
        Assert.Equal(0m, PartnerOpeningBalanceRules.PaidFromDue(7838, 0.35m, 3000));
        Assert.Equal(256.70m,
            PartnerOpeningBalanceRules.ExecutedDueFromDue(7838, 0.35m, 3000));
        // مستحق أقل من الإجمالي: مسدد كما قبل، ولا منفذ غير مسدد.
        Assert.Equal(743.30m, PartnerOpeningBalanceRules.PaidFromDue(7838, 0.35m, 2000));
        Assert.Equal(0m, PartnerOpeningBalanceRules.ExecutedDueFromDue(7838, 0.35m, 2000));
        // مستحق يساوي الإجمالي: الاثنان صفر.
        Assert.Equal(0m, PartnerOpeningBalanceRules.PaidFromDue(7838, 0.35m, 2743.30m));
        Assert.Equal(0m,
            PartnerOpeningBalanceRules.ExecutedDueFromDue(7838, 0.35m, 2743.30m));
    }

    private async Task<(Guid Branch, PartnerCategory Category, Item Service)> SetupAsync(
        string suffix)
    {
        var branch = await _db.CreateBranchAsync("OED-B-" + suffix, "فرع المنفذ " + suffix);
        await _db.CreateWarehouseAsync("OED-W-" + suffix, "مخزن المنفذ " + suffix, branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "OEDU" + suffix, NameAr = "وحدة " + suffix });
        var category = await _db.PartnerRepo.CreateCategoryAsync(PartnerKind.Customer,
            new PartnerCategoryInput { Code = "OED-C-" + suffix, NameAr = "تصنيف " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "OEDS" + suffix, NameAr = "خدمة المنفذ " + suffix, ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        return (branch, category, service);
    }

    private static PartnerInput CustomerInput(string suffix, PartnerCategory category,
        Guid branch) => new()
    {
        NameAr = "عميلة المنفذ " + suffix, CategoryId = category.Id, ScopeType = "BRANCH",
        BranchId = branch, Phone = "010" + Guid.NewGuid().ToString("N")[..8],
        WhatsAppPhone = "010" + Guid.NewGuid().ToString("N")[..8]
    };

    [Fact]
    public async Task Due_above_total_is_accepted_and_collectible_up_to_full_due()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var (branch, category, service) = await SetupAsync(suffix);
        var input = CustomerInput(suffix, category, branch);
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        {
            ServiceId = service.Id, Quantity = 7838, UnitPrice = 0.35m,
            PaidAmount = PartnerOpeningBalanceRules.PaidFromDue(7838, 0.35m, 3000),
            ExecutedDueAmount =
                PartnerOpeningBalanceRules.ExecutedDueFromDue(7838, 0.35m, 3000)
        });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);

        // إعادة فتح التعديل: المستحق يعود 3000 كما أُدخل.
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(256.70m, line.ExecutedDueAmount);
        Assert.Equal(3000m, line.RemainingAmount);

        // تحصيلات الخدمات المحجوزة وسقف التحميل: المستحق الكلي 3000.
        var outstanding = Assert.Single(await _db.BookingCollections()
            .ListOutstandingAsync(actor, branch, customer.Id));
        Assert.Equal(2743.30m, outstanding.TotalAmount);
        Assert.Equal(3000m, outstanding.RemainingAmount);
        var chargeable = await new BookingChargeRepository(_db.Factory)
            .GetChargeableAsync(branch, line.BookingId);
        Assert.Equal(3000m, chargeable.CapAmount);

        // رصيد العميل سطرًا سطرًا (نافذة الشفت): غير المحصل 3000.
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            var uncollected = await connection.ExecuteScalarAsync<decimal>(
                "SELECT uncollected_value FROM v_customer_line_paid WHERE booking_id = @id",
                new { id = line.BookingId });
            Assert.Equal(3000m, uncollected);
        }

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "OED-T" + suffix, NameAr = "خزينة المنفذ " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        BookingCollectionInput Collect(decimal amount) => new()
        {
            BranchId = branch, CustomerId = customer.Id, TreasuryId = treasuryId,
            TreasuryMethodId = methodId, DocDate = DateTime.Today,
            Lines = { new BookingCollectionLineInput
                { BookingId = line.BookingId, Amount = amount } }
        };

        // فوق المستحق مرفوض، ودفعة جزئية تخفض المستحق الكلي.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingCollections().CollectAsync(actor, Collect(3000.01m)));
        await _db.BookingCollections().CollectAsync(actor, Collect(1000));
        var afterPartial = Assert.Single(await _db.BookingCollections()
            .ListOutstandingAsync(actor, branch, customer.Id));
        Assert.Equal(2000m, afterPartial.RemainingAmount);
        // إكمال التحصيل حتى 3000 يقفل المستحق.
        await _db.BookingCollections().CollectAsync(actor, Collect(2000));
        Assert.Empty(await _db.BookingCollections()
            .ListOutstandingAsync(actor, branch, customer.Id));
    }

    [Fact]
    public async Task Editing_due_across_total_and_old_zero_balance_stay_consistent()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service) = await SetupAsync(suffix);
        var input = CustomerInput(suffix, category, branch);
        // رصيد قديم بصفر منفذ غير مسدد: مستحق أقل من الإجمالي.
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 100, UnitPrice = 10, PaidAmount = 400 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(0m, line.ExecutedDueAmount);
        Assert.Equal(600m, line.RemainingAmount);

        // تعديل من مستحق أقل (600) إلى أكبر من الإجمالي (1200).
        await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = service.Id,
                    Quantity = 100, UnitPrice = 10,
                    PaidAmount = PartnerOpeningBalanceRules.PaidFromDue(100, 10, 1200),
                    ExecutedDueAmount =
                        PartnerOpeningBalanceRules.ExecutedDueFromDue(100, 10, 1200)
                }
            });
        line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(200m, line.ExecutedDueAmount);
        Assert.Equal(1200m, line.RemainingAmount);
        var outstanding = Assert.Single(await _db.BookingCollections()
            .ListOutstandingAsync(actor, branch, customer.Id));
        Assert.Equal(1200m, outstanding.RemainingAmount);

        // والعكس: العودة لمستحق أقل يصفّر المنفذ غير المسدد ويعيد المسدد.
        await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = service.Id,
                    Quantity = 100, UnitPrice = 10,
                    PaidAmount = PartnerOpeningBalanceRules.PaidFromDue(100, 10, 600),
                    ExecutedDueAmount =
                        PartnerOpeningBalanceRules.ExecutedDueFromDue(100, 10, 600)
                }
            });
        line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(0m, line.ExecutedDueAmount);
        Assert.Equal(400m, line.PaidAmount);
        Assert.Equal(600m, line.RemainingAmount);
    }
}
