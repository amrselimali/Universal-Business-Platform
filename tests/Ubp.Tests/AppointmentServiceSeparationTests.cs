using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// فصل حجز الموعد عن حجز الخدمات: الموعد يظهر في شاشة حجز موعد فقط ولا يدخل
/// الخدمات المحجوزة أو رصيد العميلة أو المستحقات، مسودة كان أو مؤكداً. مسودة
/// حجز الخدمة لا تدخل الرصيد قبل تأكيدها، وبعده تظهر برقم BK.
/// </summary>
public sealed class AppointmentServiceSeparationTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public AppointmentServiceSeparationTests(TestDb db) => _db = db;

    [Fact]
    public async Task Appointment_never_enters_service_balance_and_service_draft_waits_for_confirmation()
    {
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("SEP-B", "فرع فصل الموعد");
        var warehouse = await _db.CreateWarehouseAsync("SEP-W", "مخزن فصل الموعد", branch);
        var item = await _db.CreateItemAsync("SEP-IT", "باكدج بلصات فصل");
        await _db.PostReceiptAsync(item, branch, warehouse, 10, 50);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "SEP-C", NameAr = "عميلة فصل الموعد" });
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "SEP-E", NameAr = "موظفة فصل الموعد", IsServiceExecutor = true
        }, actor.UserId);

        var date = new DateTime(2027, 1, 2);
        var start = new DateTimeOffset(date.AddHours(10), TimeSpan.Zero);
        await _db.AppointmentRepo.CreateAsync(Guid.CreateVersion7(), new AppointmentInput
        {
            BranchId = branch, EmployeeId = employeeId,
            StartsAt = start.AddHours(-1), EndsAt = start.AddHours(2)
        }, actor.UserId);

        var appointment = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = date, CustomerId = customer.Id,
            AssignedEmployeeId = employeeId, StartsAt = start, EndsAt = start.AddMinutes(30),
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, WarehouseId = warehouse,
                    Quantity = 1, UnitPrice = 0
                }
            }
        });
        Assert.Equal(BookingSources.Appointment, appointment.Source);
        Assert.Equal(BookingStatuses.Draft, appointment.Status);
        Assert.Null(appointment.DocNo);

        await AssertAppointmentOnlyAsync(appointment.Id, branch, customer.Id);
        var lineId = appointment.Lines.Single().Id;
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
            { BookingLineId = lineId, Quantity = 1 }));

        // تأكيد الموعد يبقيه موعداً: لا يدخل رصيد الخدمات القابلة للتنفيذ.
        var confirmedAppointment = await _db.BookingService()
            .ConfirmAsync(actor, appointment.Id);
        Assert.Equal(BookingStatuses.Confirmed, confirmedAppointment.Status);
        Assert.Equal(BookingSources.Appointment, confirmedAppointment.Source);
        await AssertAppointmentOnlyAsync(appointment.Id, branch, customer.Id);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
            { BookingLineId = lineId, Quantity = 1 }));

        // حجز خدمة يدوي بلا وقت موعد: مسودته خارج الرصيد، وبعد التأكيد يدخله.
        var serviceDraft = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = date, CustomerId = customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, WarehouseId = warehouse,
                    Quantity = 1, UnitPrice = 0
                }
            }
        });
        Assert.Equal(BookingSources.Manual, serviceDraft.Source);
        Assert.Empty((await ReservationsAsync(branch, customer.Id)).Items);

        var confirmedService = await _db.BookingService().ConfirmAsync(actor, serviceDraft.Id);
        Assert.StartsWith("BK-", confirmedService.DocNo);
        var row = Assert.Single((await ReservationsAsync(branch, customer.Id)).Items);
        Assert.Equal(serviceDraft.Id, row.BookingId);
        Assert.Equal(confirmedService.DocNo, row.BookingNo);
        Assert.Equal(1m, row.RemainingQty);

        var balance = await _db.Reservations()
            .GetCustomerServiceBalanceAsync(actor, branch, customer.Id);
        var balanceRow = Assert.Single(balance.Rows);
        Assert.Equal(1m, balanceRow.RemainingQty);
        Assert.Equal(0m, balanceRow.UnpaidAmount);
    }

    /// <summary>الصنف ليس من متطلبات حجز الموعد: يُحفظ ويُؤكَّد بلا بنود،
    /// ويظهر في حجز موعد فقط دون الخدمات المحجوزة أو رصيد العميلة.</summary>
    [Fact]
    public async Task Appointment_without_item_saves_and_confirms_outside_service_balance()
    {
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("NOIT-B", "فرع موعد بلا صنف");
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "NOIT-C", NameAr = "عميلة موعد بلا صنف" });
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "NOIT-E", NameAr = "موظفة موعد بلا صنف", IsServiceExecutor = true
        }, actor.UserId);

        var date = new DateTime(2027, 1, 3);
        var start = new DateTimeOffset(date.AddHours(10), TimeSpan.Zero);
        await _db.AppointmentRepo.CreateAsync(Guid.CreateVersion7(), new AppointmentInput
        {
            BranchId = branch, EmployeeId = employeeId,
            StartsAt = start.AddHours(-1), EndsAt = start.AddHours(2)
        }, actor.UserId);

        // مسار الإضافة الظاهرة في الشاشة بلا صنف.
        var appointment = await _db.BookingService().CreateSessionAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = date, CustomerId = customer.Id,
            AssignedEmployeeId = employeeId, StartsAt = start, EndsAt = start.AddMinutes(30)
        });
        Assert.Equal(BookingSources.Appointment, appointment.Source);
        Assert.Empty(appointment.Lines);
        await AssertAppointmentOnlyAsync(appointment.Id, branch, customer.Id);

        var confirmed = await _db.BookingService().ConfirmAsync(actor, appointment.Id);
        Assert.Equal(BookingStatuses.Confirmed, confirmed.Status);
        Assert.Empty(confirmed.Lines);
        await AssertAppointmentOnlyAsync(appointment.Id, branch, customer.Id);

        // ومسار الإنشاء العام بوقت موعد وبلا بنود لا يرفضه غياب الصنف.
        var nextDay = date.AddDays(1);
        var nextStart = new DateTimeOffset(nextDay.AddHours(10), TimeSpan.Zero);
        var second = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = nextDay, CustomerId = customer.Id,
            AssignedEmployeeId = employeeId, StartsAt = nextStart,
            EndsAt = nextStart.AddMinutes(30)
        });
        Assert.Equal(BookingSources.Appointment, second.Source);
        Assert.Empty(second.Lines);
        await AssertAppointmentOnlyAsync(second.Id, branch, customer.Id);
    }


    /// <summary>موعد قديم بصنف: يفتح ويُعدَّل ويُؤكَّد بلا صنف في الواجهة،
    /// وبنده التاريخي وإجماليه يبقيان في القاعدة دون دخول رصيد الخدمات.</summary>
    [Fact]
    public async Task Old_appointment_with_item_edits_without_item_keeping_history()
    {
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("OLDIT-B", "فرع موعد قديم بصنف");
        var warehouse = await _db.CreateWarehouseAsync("OLDIT-W", "مخزن موعد قديم", branch);
        var item = await _db.CreateItemAsync("OLDIT-IT", "صنف موعد قديم");
        await _db.PostReceiptAsync(item, branch, warehouse, 10, 50);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "OLDIT-C", NameAr = "عميلة موعد قديم" });
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "OLDIT-E", NameAr = "موظفة موعد قديم", IsServiceExecutor = true
        }, actor.UserId);

        var date = new DateTime(2027, 1, 4);
        var start = new DateTimeOffset(date.AddHours(10), TimeSpan.Zero);
        await _db.AppointmentRepo.CreateAsync(Guid.CreateVersion7(), new AppointmentInput
        {
            BranchId = branch, EmployeeId = employeeId,
            StartsAt = start.AddHours(-1), EndsAt = start.AddHours(3)
        }, actor.UserId);

        // موعد تاريخي أُنشئ بصنف مسعّر قبل إلغاء الصنف من الشاشة.
        var old = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = date, CustomerId = customer.Id,
            AssignedEmployeeId = employeeId, StartsAt = start, EndsAt = start.AddMinutes(30),
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, WarehouseId = warehouse,
                    Quantity = 1, UnitPrice = 50
                }
            }
        });
        Assert.Single(old.Lines);
        Assert.Equal(50m, old.TotalAmount);

        // التعديل كما ترسله الشاشة الآن: بلا بنود إطلاقاً.
        var edited = await _db.BookingService().UpdateAsync(actor, old.Id, old.Version,
            new BookingInput
            {
                BranchId = branch, BookingDate = date, CustomerId = customer.Id,
                AssignedEmployeeId = employeeId, StartsAt = start.AddHours(1),
                EndsAt = start.AddHours(1).AddMinutes(30), Notes = "تعديل بلا صنف"
            });
        Assert.Equal("تعديل بلا صنف", edited.Notes);
        var kept = Assert.Single(edited.Lines);
        Assert.Equal(item.Id, kept.ItemId);
        Assert.Equal(50m, edited.TotalAmount);
        await AssertAppointmentOnlyAsync(old.Id, branch, customer.Id);

        var confirmed = await _db.BookingService().ConfirmAsync(actor, old.Id);
        Assert.Equal(BookingStatuses.Confirmed, confirmed.Status);
        Assert.Single(confirmed.Lines);
        await AssertAppointmentOnlyAsync(old.Id, branch, customer.Id);
    }

    private async Task<PagedResult<ReservationRow>> ReservationsAsync(Guid branch, Guid customerId)
    {
        var actor = await _db.AdminActorAsync();
        return await _db.Reservations().ListAsync(actor,
            new PageRequest { PageSize = 25 }, customerId, onlyRemaining: false,
            branchFilterIds: new[] { branch }, openOnly: true);
    }

    private async Task AssertAppointmentOnlyAsync(Guid appointmentId, Guid branch, Guid customerId)
    {
        var actor = await _db.AdminActorAsync();
        var appointments = await _db.BookingService().ListAsync(actor, new BookingFilter
        {
            BranchIds = new[] { branch }, AppointmentOnly = true,
            Statuses = new List<string> { BookingStatuses.Draft, BookingStatuses.Confirmed },
            CustomerId = customerId
        }, new PageRequest { PageSize = 25 });
        Assert.Contains(appointments.Items, b => b.Id == appointmentId);

        Assert.Empty((await ReservationsAsync(branch, customerId)).Items);
        var balance = await _db.Reservations()
            .GetCustomerServiceBalanceAsync(actor, branch, customerId);
        Assert.Empty(balance.Rows);
        Assert.Empty(await _db.BookingCollections()
            .ListOutstandingAsync(actor, branch, customerId));
        Assert.Empty(await _db.ServiceTransferRepo.ListAvailableAsync(branch, customerId));

        var due = await _db.SalesFinance().ListDueCollectionsAsync(actor,
            new DueCollectionsFilter
            {
                BranchId = branch, CustomerId = customerId,
                Criterion = DueCollectionCriterion.AnyRemainingDue
            });
        Assert.Empty(due.Rows);

        var sheet = await new BookingSettlementRepository(_db.Factory)
            .GetSheetAsync(branch, customerId);
        Assert.NotNull(sheet);
        Assert.Empty(sheet!.Lines);
    }
}
