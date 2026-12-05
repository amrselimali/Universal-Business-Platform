using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// التعديل المباشر للأرصدة الافتتاحية: قبل أي تنفيذ/تحصيل فقط، بصلاحية مستقلة،
/// وبلا أي قيد محاسبي، مع إعادة حساب الكميات والمسدد وظهورها في كل الشاشات.
/// </summary>
public sealed partial class CustomerOpeningBalanceEditTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public CustomerOpeningBalanceEditTests(TestDb db) => _db = db;

    private static string Unique() => Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
    private static string Phone(string prefix) =>
        prefix + Guid.NewGuid().ToString("N")[..8];

    private async Task<(Guid Branch, PartnerCategory Category, Item Service, Item ServiceB)>
        SetupAsync(string suffix)
    {
        var branch = await _db.CreateBranchAsync("OBE-B-" + suffix, "فرع تعديل الأرصدة " + suffix);
        await _db.CreateWarehouseAsync("OBE-W-" + suffix, "مخزن تعديل الأرصدة " + suffix, branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "OBEU" + suffix, NameAr = "وحدة " + suffix });
        var category = await _db.PartnerRepo.CreateCategoryAsync(PartnerKind.Customer,
            new PartnerCategoryInput { Code = "OBE-C-" + suffix, NameAr = "تصنيف " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "OBES1" + suffix, NameAr = "خدمة أولى " + suffix, ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var serviceB = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "OBES2" + suffix, NameAr = "خدمة ثانية " + suffix, ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        return (branch, category, service, serviceB);
    }

    private static PartnerInput CustomerInput(string name, PartnerCategory category, Guid branch,
        string phone) => new()
    {
        NameAr = name, CategoryId = category.Id, ScopeType = "BRANCH", BranchId = branch,
        Phone = phone, WhatsAppPhone = phone
    };

    private static ActorContext LimitedActor(Guid userId, string username, Guid branch) => new()
    {
        UserId = userId, Username = username, IsAdmin = false, IsSuperAdmin = false,
        Language = "ar", AllowedBranchIds = new[] { branch }, CurrentBranchId = branch,
        TraceId = "opening-balance-edit-test"
    };

    private async Task SetPermissionsAsync(Guid userId, params string[] actions)
    {
        await _db.PermissionRepo.ReplaceUserPermissionsAsync(userId, actions.Select(action =>
            new PermissionEntry
            {
                ScreenCode = ScreenCodes.Customers, ActionCode = action, IsAllowed = true,
                Scope = PermissionScope.All
            }));
        PermissionService.InvalidateAll();
    }

    [Fact]
    public async Task Edit_updates_quantities_paid_and_all_screens_without_journal()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل تعديل " + suffix, category, branch, Phone("021"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 2, UnitPrice = 100, PaidAmount = 50 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);

        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.True(line.IsEditable);
        Assert.Equal(200m, line.TotalAmount);

        await using var connection = await _db.Factory.OpenAsync();
        var journalsBefore = await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM journal_entries WHERE branch_id = @branch",
            new { branch });

        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                    Quantity = 3, UnitPrice = 120, PaidAmount = 60
                }
            });

        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.Equal(360m, result.NewTotal);
        Assert.Equal(60m, result.NewPaid);
        Assert.Equal(160m, result.ValueDifference);
        Assert.Equal(10m, result.CashDifference);

        var bookingLine = await connection.QuerySingleAsync<(decimal Qty, decimal Price, decimal Reserved)>(
            "SELECT quantity, unit_price, reserved_qty FROM booking_lines WHERE id = @id",
            new { id = line.BookingLineId });
        Assert.Equal(3m, bookingLine.Qty);
        Assert.Equal(120m, bookingLine.Price);
        Assert.Equal(3m, bookingLine.Reserved);

        var booking = await connection.QuerySingleAsync<(decimal Total, decimal Deposit)>(
            "SELECT total_amount, deposit_amount FROM bookings WHERE id = @id",
            new { id = line.BookingId });
        Assert.Equal(360m, booking.Total);
        Assert.Equal(60m, booking.Deposit);

        var reservation = Assert.Single((await new ReservationRepository(_db.Factory).ListAsync(
            new PageRequest { PageSize = 50 }, Array.Empty<Guid>(), customer.Id, true)).Items);
        Assert.Equal(3m, reservation.RemainingQty);
        Assert.Equal(360m, reservation.RemainingValue);

        var outstanding = Assert.Single(await _db.BookingCollections()
            .ListOutstandingAsync(actor, branch, customer.Id));
        Assert.Equal(60m, outstanding.PaidAmount);
        Assert.Equal(300m, outstanding.RemainingAmount);

        var journalsAfter = await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM journal_entries WHERE branch_id = @branch",
            new { branch });
        Assert.Equal(journalsBefore, journalsAfter);

        var audit = await connection.ExecuteScalarAsync<int>("""
            SELECT count(*)::int FROM audit_log
            WHERE table_name = 'bookings' AND record_id = @id AND action = 'UPDATE'
            """, new { id = line.BookingId.ToString() });
        Assert.Equal(1, audit);
    }

    /// <summary>
    /// سعر وحدة بكسر عشري طويل (15 رقمًا) لا يمنع إدخال المسدد بقيمة الإجمالي الظاهرة:
    /// المقارنة والتخزين بدقة قرشين.
    /// </summary>
    [Fact]
    public async Task Paid_edit_accepts_the_displayed_total_with_long_decimal_unit_price()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل كسور " + suffix, category, branch, Phone("029"));
        // 3 × 666.666666666667 = 1999.999999999999 ⇒ الإجمالي المعروض 2000.00
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        {
            ServiceId = service.Id, Quantity = 3, UnitPrice = 666.666666666667m, PaidAmount = 0
        });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);

        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(2000m, line.TotalAmount);
        Assert.Equal(2000m, line.MaxPaidAmount);

        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                    Quantity = line.Quantity, UnitPrice = line.UnitPrice, PaidAmount = 2000m
                }
            });

        Assert.Equal(2000m, result.NewPaid);
        Assert.Equal(0m, result.ValueDifference);
        Assert.Equal(2000m, result.CashDifference);
        Assert.Equal(2000m, await ScalarAsync<decimal>(
            "SELECT deposit_amount FROM bookings WHERE id = @id", new { id = line.BookingId }));
    }

    /// <summary>
    /// الحالة الواقعية: السعر الأصلي بكسر طويل، والمسدد = الإجمالي الظاهر، والتسامح مع
    /// فروق الكسور ≤ 0.001 — سواء أرسلت الشاشة السعر الأصلي أو السعر المقرَّب للعرض.
    /// </summary>
    [Fact]
    public async Task Paid_edit_uses_the_original_unit_price_and_forgives_sub_cent_fractions()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل أصل السعر " + suffix, category, branch, Phone("030"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        {
            ServiceId = service.Id, Quantity = 3, UnitPrice = 666.666666666667m, PaidAmount = 0
        });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));

        // (1) السعر الأصلي بكامل علاماته + مسدد = الإجمالي الظاهر.
        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                    Quantity = line.Quantity, UnitPrice = line.UnitPrice, PaidAmount = 2000m
                }
            });
        Assert.Equal(2000m, result.NewPaid);

        // (2) تعديل السعر للسعر المقرَّب للعرض يُعتمد كما هو (تغيير حقيقي)، والمسدد داخل التسامح.
        var edited = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                    Quantity = line.Quantity, UnitPrice = 666.67m, PaidAmount = 2000.001m
                }
            });
        Assert.Equal(2000.00m, edited.NewPaid);
        Assert.Equal(0.01m, edited.ValueDifference);

        await using var connection = await _db.Factory.OpenAsync();
        var stored = await connection.QuerySingleAsync<(decimal Price, decimal Total)>(
            "SELECT l.unit_price, b.total_amount FROM booking_lines l " +
            "JOIN bookings b ON b.id = l.booking_id WHERE l.id = @id",
            new { id = line.BookingLineId });
        Assert.Equal(666.67m, stored.Price);
        Assert.Equal(2000.01m, stored.Total);
    }

    /// <summary>
    /// العكس: الإجمالي أقل من المسدد بكسر ضئيل (3 × 666.66666 = 1999.99998 مقابل مسدد 2000)
    /// — يُقبل لأن الفرق 0.00002 أصغر من تسامح 0.001، والإجمالي المخزَّن يُقرَّب لقرشين (2000.00).
    /// </summary>
    [Fact]
    public async Task Paid_slightly_above_the_total_within_tolerance_is_accepted()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل زيادة كسر " + suffix, category, branch, Phone("031"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        {
            ServiceId = service.Id, Quantity = 3, UnitPrice = 666.66666m, PaidAmount = 0
        });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(2000m, line.TotalAmount);           // العرض: 2000.00
        Assert.Equal(1999.99998m, line.Quantity * line.UnitPrice);

        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                    Quantity = line.Quantity, UnitPrice = line.UnitPrice, PaidAmount = 2000m
                }
            });

        Assert.Equal(2000m, result.NewPaid);
        Assert.Equal(2000m, result.CashDifference);   // المسدد القديم كان صفرًا

        await using var connection = await _db.Factory.OpenAsync();
        var booking = await connection.QuerySingleAsync<(decimal Total, decimal Deposit)>(
            "SELECT total_amount, deposit_amount FROM bookings WHERE id = @id",
            new { id = line.BookingId });
        Assert.Equal(2000m, booking.Total);
        Assert.Equal(2000m, booking.Deposit);
    }

}
