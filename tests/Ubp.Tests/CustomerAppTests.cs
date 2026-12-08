using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تطبيق العملاء — 0278: التفعيل من الاستقبال، الدخول برقم الموبايل، القفل بعد المحاولات الخاطئة،
/// والأهم: كل عميل يرى بياناته فقط.
/// </summary>
public sealed class CustomerAppTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public CustomerAppTests(TestDb db) => _db = db;

    private async Task EnableAppAsync(ActorContext actor) =>
        await _db.CustomerAppAdmin().SaveSettingsAsync(actor, new CustomerAppSettings
        {
            Enabled = true, AppName = "باربي", PrimaryColor = "#E91E8C",
            DownloadUrl = "https://example.com/app.apk", ShowEmployee = true
        });

    private async Task<Partner> CustomerAsync(ActorContext actor, Guid branch, string suffix,
        string phone)
    {
        var category = await _db.PartnerRepo.CreateCategoryAsync(PartnerKind.Customer,
            new PartnerCategoryInput { Code = "CA-CAT-" + suffix, NameAr = "تصنيف تطبيق " + suffix });
        return await _db.Partners().CreateAsync(actor, PartnerKind.Customer, new PartnerInput
        {
            NameAr = "عميل تطبيق " + suffix, CategoryId = category.Id, ScopeType = "BRANCH",
            BranchId = branch, Phone = phone, WhatsAppPhone = phone, NoOpeningBalance = true
        });
    }

    private async Task<CustomerAppIdentity> LoginReadyAsync(string phone, string temporary,
        string password)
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

    [Fact]
    public async Task Customer_sees_only_own_packages_and_sessions()
    {
        var actor = await _db.AdminActorAsync();
        await EnableAppAsync(actor);
        var branch = await _db.CreateBranchAsync("CA-B-1", "فرع التطبيق 1");
        var warehouse = await _db.CreateWarehouseAsync("CA-W-1", "مخزن التطبيق 1", branch);
        var item = await _db.CreateItemAsync("CA-IT-1", "جلسة ليزر تطبيق");
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync(
                "UPDATE items SET item_type = 'SERVICE', execution_mode = 'reserved' WHERE id = @id",
                new { id = item.Id });
        }
        // التنفيذ يحتاج موظفًا منفّذًا وشفتًا مفتوحًا للفرع (قواعد لاحقة على 0278).
        var executor = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(executor, new EmployeeInput
        {
            Code = "CA-E-1", NameAr = "منفّذ تطبيق", BranchId = branch, IsServiceExecutor = true
        }, actor.UserId);
        await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput { NormalShift = true, BranchId = branch });
        var mine = await CustomerAsync(actor, branch, "1A", "01055500001");
        var other = await CustomerAsync(actor, branch, "1B", "01055500002");
        foreach (var (customer, qty) in new[] { (mine, 5m), (other, 8m) })
        {
            var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
            {
                BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
                Lines = { new BookingLineInput { ItemId = item.Id, UnitId = item.BaseUnitId,
                    WarehouseId = warehouse, Quantity = qty, UnitPrice = 100 } }
            });
            await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);
            var line = (await _db.BookingService().GetAsync(actor, booking.Id)).Lines.Single();
            await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
            { BookingLineId = line.Id, Quantity = 2, EmployeeId = executor });
        }

        var admin = _db.CustomerAppAdmin();
        var activation = await admin.ActivateAsync(actor, mine.Id, resetPassword: false);
        Assert.Matches("^[0-9]{6}$", activation.TemporaryPassword);
        Assert.Contains("wa.me/201055500001", activation.WhatsAppUrl);
        await admin.ActivateAsync(actor, other.Id, resetPassword: false);

        // يدخل بصيغة دولية وأرقام عربية: نفس الحساب.
        var app = _db.CustomerApp();
        var arabicDigits = string.Concat(activation.TemporaryPassword.Select(ch => (char)('٠' + (ch - '0'))));
        var first = await app.LoginAsync("+20 10 5550 0001", arabicDigits, "127.0.0.1");
        Assert.True(first.Success, first.ErrorKey);
        Assert.True(first.MustChangePassword);
        var pending = (await app.AuthenticateAsync(first.Token))!;
        var blocked = await Assert.ThrowsAsync<ForbiddenException>(() => app.GetHomeAsync(pending));
        Assert.Equal("customer_app.must_change_password", blocked.Code);

        var identity = await LoginReadyAsync("01055500001", activation.TemporaryPassword, "my-pass-1");
        Assert.Equal(new[] { mine.Id }, identity.CustomerIds);

        var packages = await app.ListPackagesAsync(identity);
        var package = Assert.Single(packages);
        Assert.Equal(5m, package.BookedQty);
        Assert.Equal(3m, package.RemainingQty);
        Assert.Null(package.UnitPrice); // سعر الجلسة مخفي افتراضيًا

        var sessions = await app.ListSessionsAsync(identity);
        var session = Assert.Single(sessions);
        Assert.Equal(2m, session.Quantity);

        var home = await app.GetHomeAsync(identity);
        Assert.Equal(3m, home.RemainingSessions);
        Assert.Equal(mine.NameAr, home.Name);
    }

    [Fact]
    public async Task Wrong_passwords_lock_the_account_and_disabled_accounts_cannot_log_in()
    {
        var actor = await _db.AdminActorAsync();
        await EnableAppAsync(actor);
        var branch = await _db.CreateBranchAsync("CA-B-2", "فرع التطبيق 2");
        var customer = await CustomerAsync(actor, branch, "2A", "01055500003");
        var activation = await _db.CustomerAppAdmin().ActivateAsync(actor, customer.Id, false);
        var app = _db.CustomerApp();

        for (var i = 0; i < 5; i++)
            Assert.Equal("customer_app.invalid_credentials",
                (await app.LoginAsync("01055500003", "000000x", null)).ErrorKey);
        Assert.Equal("customer_app.locked",
            (await app.LoginAsync("01055500003", activation.TemporaryPassword, null)).ErrorKey);

        // إعادة التعيين من الاستقبال تفتح القفل بكلمة مرور جديدة.
        var reset = await _db.CustomerAppAdmin().ActivateAsync(actor, customer.Id, true);
        Assert.True((await app.LoginAsync("01055500003", reset.TemporaryPassword, null)).Success);

        await _db.CustomerAppAdmin().SetActiveAsync(actor, customer.Id, false);
        Assert.Equal("customer_app.disabled",
            (await app.LoginAsync("01055500003", reset.TemporaryPassword, null)).ErrorKey);
        Assert.Equal("customer_app.invalid_credentials",
            (await app.LoginAsync("01099999999", "123456", null)).ErrorKey);
    }

    [Fact]
    public async Task Same_phone_in_two_branches_shares_one_account_and_staff_need_permission()
    {
        var actor = await _db.AdminActorAsync();
        await EnableAppAsync(actor);
        var branchA = await _db.CreateBranchAsync("CA-B-3", "فرع التطبيق 3");
        var branchB = await _db.CreateBranchAsync("CA-B-4", "فرع التطبيق 4");
        var inA = await CustomerAsync(actor, branchA, "3A", "01055500004");
        var inB = await CustomerAsync(actor, branchB, "3B", "01055500004");

        var activation = await _db.CustomerAppAdmin().ActivateAsync(actor, inA.Id, false);
        var linked = await _db.CustomerAppAdmin().ActivateAsync(actor, inB.Id, false);
        Assert.True(linked.AccountExisted);
        Assert.Equal("", linked.TemporaryPassword); // لا تتغير كلمة المرور عند الربط

        var identity = await LoginReadyAsync("01055500004", activation.TemporaryPassword, "pass-xyz");
        Assert.Equal(2, identity.CustomerIds.Count);
        Assert.Contains(inA.Id, identity.CustomerIds);
        Assert.Contains(inB.Id, identity.CustomerIds);

        var userId = await _db.CreateUserAsync("ca-noperm", "Passw0rd!", new[] { branchA });
        var noPermission = new ActorContext
        {
            UserId = userId, Username = "ca-noperm", Language = "ar",
            AllowedBranchIds = new[] { branchA }, TraceId = "test"
        };
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.CustomerAppAdmin().ActivateAsync(noPermission, inA.Id, true));
    }

    [Fact]
    public async Task App_switched_off_rejects_login_and_existing_tokens()
    {
        var actor = await _db.AdminActorAsync();
        await EnableAppAsync(actor);
        var branch = await _db.CreateBranchAsync("CA-B-5", "فرع التطبيق 5");
        var customer = await CustomerAsync(actor, branch, "5A", "01055500005");
        var activation = await _db.CustomerAppAdmin().ActivateAsync(actor, customer.Id, false);
        var app = _db.CustomerApp();
        var login = await app.LoginAsync("01055500005", activation.TemporaryPassword, null);
        Assert.True(login.Success);
        Assert.Null(await app.AuthenticateAsync("not-a-real-token"));

        await _db.CustomerAppAdmin().SaveSettingsAsync(actor, new CustomerAppSettings { Enabled = false });
        try
        {
            Assert.Null(await app.AuthenticateAsync(login.Token));
            Assert.Equal("customer_app.not_enabled",
                (await app.LoginAsync("01055500005", activation.TemporaryPassword, null)).ErrorKey);
        }
        finally { await EnableAppAsync(actor); }
    }
}
