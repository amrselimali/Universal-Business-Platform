using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// أبلكيشن الموظفين — 0225: إعدادات الشاشات والأعمدة من الويب، وقائمة الخدمات المحجوزة بالأعمدة
/// المختارة، والتنفيذ من الموبايل بنفس قواعد الموقع.
/// </summary>
public sealed class MobileAppTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public MobileAppTests(TestDb db) => _db = db;

    [Fact]
    public void Defaults_show_reserved_services_with_the_four_main_columns_and_execute()
    {
        var config = MobileAppCatalog.Normalize(null);
        var screen = Assert.Single(config.Screens);
        Assert.Equal(MobileAppCatalog.Reservations, screen.Key);
        Assert.True(screen.Enabled);
        Assert.Equal(new[] { "customer", "item", "remaining", "due" }, screen.Columns);
        Assert.Equal(new[] { MobileAppCatalog.ActionExecute }, screen.Actions);
    }

    [Fact]
    public void Normalize_keeps_saved_order_and_drops_unknown_keys()
    {
        var config = MobileAppCatalog.Normalize(new MobileAppConfig
        {
            Screens =
            {
                new MobileScreenConfig
                {
                    Key = MobileAppCatalog.Reservations, Enabled = true,
                    Columns = { "due", "customer", "hacked", "due" }, Actions = { "delete_all" }
                },
                new MobileScreenConfig { Key = "unknown_screen", Enabled = true }
            }
        });
        var screen = Assert.Single(config.Screens);
        Assert.Equal(new[] { "due", "customer" }, screen.Columns);
        Assert.Empty(screen.Actions);
    }

    [Fact]
    public async Task Reserved_services_list_follows_the_settings_and_execution_works_from_mobile()
    {
        var actor = await _db.AdminActorAsync();
        var mobile = _db.MobileApp();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.CustomerReceivable,
            chart["1110"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.SalesRevenue,
            chart["4100"].Id);
        var branch = await _db.CreateBranchAsync("MA-B-1", "فرع الموبايل");
        var warehouse = await _db.CreateWarehouseAsync("MA-W-1", "مخزن الموبايل", branch);
        var item = await _db.CreateItemAsync("MA-IT-1", "جلسة موبايل");
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync(
                "UPDATE items SET item_type = 'SERVICE', execution_mode = 'reserved' WHERE id = @id",
                new { id = item.Id });
        }
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "MA-C-1", NameAr = "عميلة الموبايل" });
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            Lines = { new BookingLineInput { ItemId = item.Id, UnitId = item.BaseUnitId,
                WarehouseId = warehouse, Quantity = 6, UnitPrice = 250 } }
        });
        await _db.BookingService().ConfirmAsync(actor, booking.Id);
        var line = (await _db.BookingService().GetAsync(actor, booking.Id)).Lines.Single();
        var employee = await _db.MasterData().SaveEmployeeAsync(actor, null, 0, new EmployeeInput
        { NameAr = "دكتورة الموبايل", IsServiceExecutor = true, BranchId = branch });

        await mobile.SaveConfigAsync(actor, new MobileAppConfig
        {
            Screens = { new MobileScreenConfig
            {
                Key = MobileAppCatalog.Reservations, Enabled = true,
                Columns = { "remaining", "customer", "booked" },
                Actions = { MobileAppCatalog.ActionExecute }
            } }
        });

        var page = await mobile.ListReservationsAsync(actor, "عميلة الموبايل", new[] { branch }, 1, true);
        Assert.Equal(new[] { "remaining", "customer", "booked" }, page.Columns.Select(c => c.Key));
        var row = Assert.Single(page.Items, i => i.BookingLineId == line.Id);
        Assert.Equal("6", row.Values["remaining"]);
        Assert.Equal("عميلة الموبايل", row.Values["customer"]);
        Assert.False(row.Values.ContainsKey("due")); // عمود غير مختار لا يُرسل

        var form = await mobile.GetExecutionFormAsync(actor, line.Id);
        Assert.True(form.EmployeeRequired);
        Assert.Contains(form.Employees, e => e.Id == employee.Id);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            mobile.ExecuteAsync(actor, line.Id, new MobileExecuteRequest { Quantity = 2 }));
        await mobile.ExecuteAsync(actor, line.Id,
            new MobileExecuteRequest { Quantity = 2, EmployeeId = employee.Id });
        var after = await mobile.ListReservationsAsync(actor, "عميلة الموبايل", new[] { branch }, 1, true);
        Assert.Equal("4", Assert.Single(after.Items, i => i.BookingLineId == line.Id).Values["remaining"]);

        // إيقاف التنفيذ من شاشة الإعدادات يمنعه من الموبايل حتى للمدير.
        await mobile.SaveConfigAsync(actor, new MobileAppConfig
        {
            Screens = { new MobileScreenConfig
            { Key = MobileAppCatalog.Reservations, Enabled = true, Columns = { "customer" } } }
        });
        var blocked = await Assert.ThrowsAsync<ForbiddenException>(() =>
            mobile.ExecuteAsync(actor, line.Id, new MobileExecuteRequest { Quantity = 1, EmployeeId = employee.Id }));
        Assert.Equal("mobile_app.action_disabled", blocked.Code);

        await Assert.ThrowsAsync<ValidationAppException>(() => mobile.SaveConfigAsync(actor,
            new MobileAppConfig { Screens = { new MobileScreenConfig
            { Key = MobileAppCatalog.Reservations, Enabled = true } } }));
        await mobile.SaveConfigAsync(actor, MobileAppCatalog.Normalize(null));
    }

    [Fact]
    public async Task Settings_screen_and_mobile_data_require_permissions()
    {
        var branch = await _db.CreateBranchAsync("MA-B-2", "فرع صلاحيات الموبايل");
        var userId = await _db.CreateUserAsync("ma-noperm", "Passw0rd!", new[] { branch });
        var noPermission = new ActorContext
        {
            UserId = userId, Username = "ma-noperm", Language = "ar",
            AllowedBranchIds = new[] { branch }, TraceId = "test"
        };
        var mobile = _db.MobileApp();
        await Assert.ThrowsAsync<ForbiddenException>(() => mobile.GetConfigAsync(noPermission));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            mobile.SaveConfigAsync(noPermission, MobileAppCatalog.Normalize(null)));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            mobile.ListReservationsAsync(noPermission, null, null, 1, true));
    }
}
