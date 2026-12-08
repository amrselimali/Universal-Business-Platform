using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// متجر وحجز تطبيق العملاء (0279): الخانات من مواعيد الموظفين، طلب الحجز وتأكيده من الاستقبال،
/// طلب الشراء، الإحالة، وإن العميلة ماتشوفش غير طلباتها.
/// </summary>
public sealed class CustomerAppStoreTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public CustomerAppStoreTests(TestDb db) => _db = db;

    [Fact]
    public async Task Booking_request_uses_free_slots_and_reception_confirms_it()
    {
        var actor = await _db.AdminActorAsync();
        await _db.CustomerAppAdmin().SaveSettingsAsync(actor, new CustomerAppSettings
        {
            Enabled = true, AppName = "باربي", PrimaryColor = "#E91E8C", SlotMinutes = 60,
            BookingDaysAhead = 14, ReferralRewardText = "جلسة هدية"
        });
        var branch = await _db.CreateBranchAsync("CS-B-1", "فرع متجر 1");
        var employee = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employee, new EmployeeInput
        {
            Code = "CS-E-1", NameAr = "دكتورة متجر", BranchId = branch, IsServiceExecutor = true
        }, actor.UserId);

        // بكرة من 10 لـ 14 بتوقيت القاهرة، ومنها 11-12 محجوزة لعميلة على نفس الدكتورة.
        var cairo = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, cairo).Date).AddDays(1);
        DateTimeOffset At(int hour)
        {
            var local = day.ToDateTime(new TimeOnly(hour, 0));
            return new DateTimeOffset(local, cairo.GetUtcOffset(local));
        }
        var customer = await CustomerAsync(actor, branch, "S1", "01066600001");
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("""
                INSERT INTO appointments (branch_id, employee_id, starts_at, ends_at)
                VALUES (@branch, @employee, @s1, @e1);
                INSERT INTO bookings (branch_id, booking_date, customer_id, status, assigned_employee_id,
                                      starts_at, ends_at)
                VALUES (@branch, @date, @customer, 'confirmed', @employee, @s2, @e2);
                """, new
            {
                branch, employee, customer = customer.Id, date = day.ToDateTime(TimeOnly.MinValue),
                s1 = At(10).ToUniversalTime(), e1 = At(14).ToUniversalTime(),
                s2 = At(11).ToUniversalTime(), e2 = At(12).ToUniversalTime()
            });
        }

        var activation = await _db.CustomerAppAdmin().ActivateAsync(actor, customer.Id, resetPassword: false);
        var identity = await LoginReadyAsync("01066600001", activation.TemporaryPassword, "store-pass-1");
        var store = _db.CustomerAppStore();

        var slots = await store.ListSlotsAsync(identity, branch, day);
        Assert.Equal(new[] { At(10), At(12), At(13) }, slots);

        await Assert.ThrowsAsync<ValidationAppException>(() =>
            store.RequestBookingAsync(identity, branch, At(11), "ليزر", null));
        var requestId = await store.RequestBookingAsync(identity, branch, At(12), "ليزر فل بودي", "بعد الشغل");

        var admin = _db.CustomerAppStoreAdmin();
        var pending = await admin.ListRequestsAsync(actor, "pending", branch);
        var row = Assert.Single(pending);
        Assert.Equal(requestId, row.Id);
        Assert.Equal(customer.Id, row.CustomerId);
        Assert.Equal(At(12), row.RequestedStart);

        await admin.HandleRequestAsync(actor, requestId, confirm: true, "اتأكد مع د/ متجر");
        await Assert.ThrowsAsync<ConflictException>(() =>
            admin.HandleRequestAsync(actor, requestId, confirm: false, null));
        var mine = Assert.Single(await store.ListMyRequestsAsync(identity));
        Assert.Equal("confirmed", mine.Status);
        Assert.Equal("اتأكد مع د/ متجر", mine.StaffNote);

        // شراء كارت من الكتالوج.
        var card = new CustomerAppCatalogItem
        {
            Kind = "card", Title = "كارت 1000 بلص", Quantity = 1000, Price = 1400, Shareable = true
        };
        await admin.SaveCatalogAsync(actor, card);
        Assert.Contains(await store.ListCatalogAsync(identity), x => x.Id == card.Id);
        var purchase = await store.RequestPurchaseAsync(identity, branch, card.Id, null, null);
        await store.CancelMyRequestAsync(identity, purchase);
        Assert.Equal("cancelled", (await store.ListMyRequestsAsync(identity)).Single(x => x.Id == purchase).Status);

        // الإحالة: كود ثابت، ونفس الرقم مايتسجلش مرتين، ولا رقم العميلة نفسها.
        var membership = await store.GetMembershipAsync(identity);
        Assert.Matches("^[A-Z2-9]{7}$", membership.ReferralCode!);
        Assert.Equal(membership.ReferralCode, (await store.GetMembershipAsync(identity)).ReferralCode);
        Assert.Equal("جلسة هدية", membership.ReferralRewardText);
        await store.ReferFriendAsync(identity, "صاحبة", "01066600099");
        await Assert.ThrowsAsync<ValidationAppException>(() => store.ReferFriendAsync(identity, "تانية", "01066600099"));
        await Assert.ThrowsAsync<ValidationAppException>(() => store.ReferFriendAsync(identity, "أنا", "01066600001"));
        Assert.Contains(await admin.ListReferralsAsync(actor), r => r.FriendPhone == "01066600099");
    }

    private async Task<Partner> CustomerAsync(ActorContext actor, Guid branch, string suffix, string phone)
    {
        var category = await _db.PartnerRepo.CreateCategoryAsync(PartnerKind.Customer,
            new PartnerCategoryInput { Code = "CS-CAT-" + suffix, NameAr = "تصنيف متجر " + suffix });
        return await _db.Partners().CreateAsync(actor, PartnerKind.Customer, new PartnerInput
        {
            NameAr = "عميلة متجر " + suffix, CategoryId = category.Id, ScopeType = "BRANCH",
            BranchId = branch, Phone = phone, WhatsAppPhone = phone, NoOpeningBalance = true
        });
    }

    private async Task<CustomerAppIdentity> LoginReadyAsync(string phone, string temporary, string password)
    {
        var app = _db.CustomerApp();
        var login = await app.LoginAsync(phone, temporary, "127.0.0.1");
        Assert.True(login.Success, login.ErrorKey);
        var identity = (await app.AuthenticateAsync(login.Token))!;
        if (login.MustChangePassword)
        {
            await app.ChangePasswordAsync(identity, temporary, password);
            identity = (await app.AuthenticateAsync(login.Token))!;
        }
        return identity;
    }
}
