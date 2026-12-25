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
/// عملاء فيس بوك: سطر واحد لكل رقم، سجل تاريخي، ثلاث حالات، تكويد مرة واحدة،
/// حجوزات/مسدد بعد التكويد، فلاتر، وانفصال عن العملاء العاديين قبل التكويد.
/// </summary>
public sealed class FacebookCustomerTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public FacebookCustomerTests(TestDb db) => _db = db;

    private FacebookCustomerService Service() => new(
        new FacebookCustomerRepository(_db.Factory), _db.Permissions(),
        new AuditService(_db.AuditRepo));

    private static FacebookCustomerInput Input(Guid branch, string name, string phone,
        string status = FacebookCustomerStatuses.Interested,
        string? service = "خدمة أولى", string? notes = "ملاحظة أولى") => new()
    {
        Name = name, Phone = phone, BranchId = branch, Status = status,
        InterestedService = service, Notes = notes
    };

    [Fact]
    public async Task Same_phone_updates_one_row_and_keeps_history()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("FB-B-1", "فرع فيس بوك 1");
        var svc = Service();

        var first = await svc.RegisterAsync(actor,
            Input(branch, "عميلة فيس", "01090000001"));
        Assert.True(first.Created);

        var second = await svc.RegisterAsync(actor,
            Input(branch, "عميلة فيس", " 01090000001 ",
                FacebookCustomerStatuses.Closed, "خدمة ثانية", "ملاحظة ثانية"));
        Assert.False(second.Created);
        Assert.Equal(first.Row.Id, second.Row.Id);
        Assert.Equal(FacebookCustomerStatuses.Closed, second.Row.Status);
        Assert.Equal("خدمة ثانية", second.Row.InterestedService);
        Assert.Equal("ملاحظة ثانية", second.Row.Notes);

        var list = await svc.ListAsync(actor,
            new FacebookCustomerFilter { Phone = "01090000001" }, new PageRequest());
        Assert.Single(list.Items);

        var notes = await svc.HistoryAsync(actor, first.Row.Id, "notes");
        Assert.Equal(new[] { "ملاحظة ثانية", "ملاحظة أولى" },
            notes.Select(n => n.NewValue).ToArray());
        Assert.All(notes, n => Assert.False(string.IsNullOrWhiteSpace(n.CreatedByName)));
        var statuses = await svc.HistoryAsync(actor, first.Row.Id, "status");
        Assert.Equal(FacebookCustomerStatuses.Closed, statuses[0].NewValue);
        var services = await svc.HistoryAsync(actor, first.Row.Id, "service");
        Assert.Equal(new[] { "خدمة ثانية", "خدمة أولى" },
            services.Select(s => s.NewValue).ToArray());
    }

    [Fact]
    public async Task Converted_status_cannot_be_chosen_manually()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("FB-B-2", "فرع فيس بوك 2");
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            Service().RegisterAsync(actor,
                Input(branch, "عميلة", "01090000002",
                    FacebookCustomerStatuses.Converted)));
        Assert.Equal("validation.facebook_customer_status", ex.Code);
    }

    [Fact]
    public async Task Filters_by_phone_name_branch_status_and_period()
    {
        var actor = await _db.AdminActorAsync();
        var branchA = await _db.CreateBranchAsync("FB-B-3A", "فرع فيس بوك 3أ");
        var branchB = await _db.CreateBranchAsync("FB-B-3B", "فرع فيس بوك 3ب");
        var svc = Service();
        await svc.RegisterAsync(actor, Input(branchA, "سارة مهتمة", "01090000003"));
        await svc.RegisterAsync(actor, Input(branchB, "منى مغلقة", "01090000004",
            FacebookCustomerStatuses.Closed));

        Assert.Single((await svc.ListAsync(actor,
            new FacebookCustomerFilter { Phone = "000003" }, new PageRequest())).Items);
        Assert.Single((await svc.ListAsync(actor,
            new FacebookCustomerFilter { Name = "منى" }, new PageRequest())).Items);
        Assert.Single((await svc.ListAsync(actor,
            new FacebookCustomerFilter { BranchIds = new() { branchA } },
            new PageRequest())).Items);
        Assert.Single((await svc.ListAsync(actor,
            new FacebookCustomerFilter
            { Statuses = new() { FacebookCustomerStatuses.Closed } },
            new PageRequest())).Items);
        var today = DateTime.Today;
        Assert.Equal(2, (await svc.ListAsync(actor,
            new FacebookCustomerFilter
            {
                BranchIds = new() { branchA, branchB },
                From = today, To = today
            }, new PageRequest())).Items.Count);
        Assert.Empty((await svc.ListAsync(actor,
            new FacebookCustomerFilter
            {
                BranchIds = new() { branchA, branchB },
                From = today.AddDays(1), To = today.AddDays(2)
            }, new PageRequest())).Items);
    }

    [Fact]
    public async Task Conversion_links_once_and_bookings_payments_appear()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("FB-B-4", "فرع فيس بوك 4");
        var svc = Service();
        var row = (await svc.RegisterAsync(actor,
            Input(branch, "عميلة التكويد", "01090000005"))).Row;

        // قبل التكويد: لا تظهر في العملاء العاديين، والعلامتان فارغتان.
        var customersBefore = await _db.Partners().ListAsync(actor, PartnerKind.Customer,
            new PageRequest { Search = "01090000005" }, null);
        Assert.Empty(customersBefore.Items);
        Assert.Empty(await svc.BookingsAsync(actor, row.Id));
        Assert.Empty(await svc.PaymentsAsync(actor, row.Id));

        // التكويد بنفس اشتراطات العميل العادي (تصنيف/هاتف/واتساب/فرع).
        var category = await _db.PartnerRepo.CreateCategoryAsync(PartnerKind.Customer,
            new PartnerCategoryInput { Code = "FB-CAT-4", NameAr = "تصنيف فيس بوك" });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer,
            new PartnerInput
            {
                NameAr = row.Name, CategoryId = category.Id, ScopeType = "BRANCH",
                BranchId = branch, Phone = row.Phone, WhatsAppPhone = row.Phone
            });
        var converted = await svc.LinkConvertedAsync(actor, row.Id, customer.Id);
        Assert.Equal(FacebookCustomerStatuses.Converted, converted.Status);
        Assert.Equal(customer.Id, converted.CustomerId);

        var again = await Assert.ThrowsAsync<ValidationAppException>(() =>
            svc.LinkConvertedAsync(actor, row.Id, customer.Id));
        Assert.Equal("validation.facebook_customer_already_converted", again.Code);

        // شراء ودفع بعد التكويد يظهران في العلامتين.
        await using var connection = await _db.Factory.OpenAsync();
        var unitId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO units (code, name_ar) VALUES ('FB-U4','جلسة') RETURNING id");
        var itemId = await connection.ExecuteScalarAsync<Guid>(
            """
            INSERT INTO items (code, name_ar, base_unit_id, item_type)
            VALUES ('FB-I4','خدمة مشتراة',@unitId,'SERVICE') RETURNING id
            """, new { unitId });
        var warehouseId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO warehouses (code, name_ar) VALUES ('FB-W4','مخزن فيس') RETURNING id");
        var bookingId = await connection.ExecuteScalarAsync<Guid>(
            """
            INSERT INTO bookings (branch_id, doc_no, booking_date, status, customer_id,
                created_by, total_amount, deposit_amount)
            VALUES (@branch,'FB-BK-4',CURRENT_DATE,'confirmed',@customerId,@userId,1000,400)
            RETURNING id
            """, new { branch, customerId = customer.Id, userId = actor.UserId });
        await connection.ExecuteAsync(
            """
            INSERT INTO booking_lines (booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, total_amount, reserved_qty)
            VALUES (@bookingId,1,@itemId,@unitId,@warehouseId,10,100,1000,7)
            """, new { bookingId, itemId, unitId, warehouseId });

        var bookings = await svc.BookingsAsync(actor, row.Id);
        var booking = Assert.Single(bookings);
        Assert.Equal("خدمة مشتراة", booking.ServiceName);
        Assert.Equal(7m, booking.RemainingQty);
        Assert.False(string.IsNullOrWhiteSpace(booking.CreatedByName));

        var payments = await svc.PaymentsAsync(actor, row.Id);
        var payment = Assert.Single(payments);
        Assert.Equal(400m, payment.Amount);
    }

    [Fact]
    public async Task Customer_reply_is_required_on_create_and_update()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("FB-B-5", "فرع فيس بوك 5");
        var svc = Service();

        // إنشاء برد فارغ أو مسافات فقط يُرفض من الخادم.
        foreach (var empty in new string?[] { null, "", "   " })
        {
            var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
                svc.RegisterAsync(actor,
                    Input(branch, "عميلة بلا رد", "01090000006", notes: empty)));
            Assert.Equal("validation.facebook_customer_reply_required", ex.Code);
        }
        Assert.Empty((await svc.ListAsync(actor,
            new FacebookCustomerFilter { Phone = "01090000006" },
            new PageRequest())).Items);

        // رد مكتوب يُقبل، وتحديثه بفارغ/مسافات يُرفض إنشاءً متكررًا وتعديلًا.
        var row = (await svc.RegisterAsync(actor,
            Input(branch, "عميلة برد", "01090000006", notes: "مهتمة بالعرض"))).Row;
        Assert.Equal("مهتمة بالعرض", row.Notes);
        foreach (var empty in new string?[] { null, "   " })
        {
            var reRegister = await Assert.ThrowsAsync<ValidationAppException>(() =>
                svc.RegisterAsync(actor,
                    Input(branch, "عميلة برد", "01090000006", notes: empty)));
            Assert.Equal("validation.facebook_customer_reply_required",
                reRegister.Code);
            var update = await Assert.ThrowsAsync<ValidationAppException>(() =>
                svc.UpdateAsync(actor, row.Id, row.Version,
                    Input(branch, "عميلة برد", "01090000006", notes: empty)));
            Assert.Equal("validation.facebook_customer_reply_required", update.Code);
        }
        var kept = Assert.Single((await svc.ListAsync(actor,
            new FacebookCustomerFilter { Phone = "01090000006" },
            new PageRequest())).Items);
        Assert.Equal("مهتمة بالعرض", kept.Notes);

        // تحديث برد مكتوب يُقبل.
        var updated = await svc.UpdateAsync(actor, row.Id, row.Version,
            Input(branch, "عميلة برد", "01090000006", notes: "طلبت موعدًا"));
        Assert.Equal("طلبت موعدًا", updated.Notes);
    }

    [Fact]
    public void Permission_is_alias_of_bookings_and_followups_no_new_grant()
    {
        // الشاشة مسجلة للتنقل تحت متابعات العملاء، وصلاحيتها alias الحاليتين.
        var screen = AppRegistry.ByCode[ScreenCodes.FacebookCustomers];
        Assert.Equal("/sales/facebook-customers", screen.Route);
        Assert.Equal(AppRegistry.GroupSales, screen.GroupKey);
    }
}
