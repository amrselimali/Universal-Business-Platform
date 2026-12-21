using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// رصيد العميل من الخدمات في تقرير الشفت بلا مواعيد محجوزة (0331): الموعد
/// مسودة أو مؤكداً أو قديماً مسعّراً بوقت بداية بمصدر manual لا يدخل كمية
/// متبقية ولا مبالغ غير مسددة، حياً في شفت مفتوح ولا في لقطة إغلاقه،
/// وسطر موعد داخل لقطة قديمة لا يُعرض ولا يدخل الإجمالي. الخدمة المحجوزة
/// للتنفيذ تظهر بكمية ومستحق صحيحين، وشاشة حجز موعد كما هي.
/// </summary>
public sealed class ShiftBalanceAppointmentTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ShiftBalanceAppointmentTests(TestDb db) => _db = db;

    [Fact]
    public async Task Appointments_never_enter_shift_customer_balance_live_or_snapshot()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("SBA-B", "فرع رصيد بلا مواعيد");
        var warehouse = await _db.CreateWarehouseAsync("SBA-W", "مخزن رصيد بلا مواعيد", branch);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "SBA-C", NameAr = "عميلة رصيد بلا مواعيد" });
        await _db.TreasuryRepo.CreateTreasuryAsync(Guid.CreateVersion7(),
            new TreasuryInput
            {
                BranchId = branch, Code = "SBA-T", NameAr = "خزينة رصيد بلا مواعيد",
                TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
            }, actor.UserId);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });

        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
            { Code = "SBA-U", NameAr = "وحدة رصيد بلا مواعيد" });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "SBA-SV", NameAr = "خدمة رصيد بلا مواعيد", ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        await SqlAsync("UPDATE items SET execution_mode = 'direct' WHERE id = @id",
            new { id = item.Id });

        BookingLineInput Line(decimal qty, decimal price) => new()
        {
            ItemId = item.Id, UnitId = item.BaseUnitId, WarehouseId = warehouse,
            Quantity = qty, UnitPrice = price
        };

        // خدمة محجوزة للتنفيذ: 2 × 50 بلا سداد، نُفذت واحدة في الشفت.
        var service = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            Lines = { Line(2, 50) }
        });
        await _db.BookingRepo.ConfirmAsync(service.Id, actor.UserId, reserveStock: false);
        var serviceLineId = await ScalarAsync<Guid>(
            "SELECT id FROM booking_lines WHERE booking_id = @id", new { id = service.Id });
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
            { BookingLineId = serviceLineId, Quantity = 1 });

        // موعد مسعّر بوقت: 3 × 50 — عدده وقيمته لا يدخلان الرصيد بأي حالة.
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "SBA-E", NameAr = "موظفة رصيد بلا مواعيد", IsServiceExecutor = true
        }, actor.UserId);
        var start = new DateTimeOffset(DateTime.Today.AddDays(1).AddHours(10), TimeSpan.Zero);
        await _db.AppointmentRepo.CreateAsync(Guid.CreateVersion7(), new AppointmentInput
        {
            BranchId = branch, EmployeeId = employeeId,
            StartsAt = start.AddHours(-1), EndsAt = start.AddHours(2)
        }, actor.UserId);
        var appointment = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = start.Date, CustomerId = customer.Id,
            AssignedEmployeeId = employeeId,
            StartsAt = start, EndsAt = start.AddMinutes(30),
            Lines = { Line(3, 50) }
        });
        Assert.Equal(BookingSources.Appointment, appointment.Source);

        async Task AssertBalanceAsync(string source)
        {
            var balance = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
                actor, shift.Id, customer.Id);
            Assert.Equal(source, balance.Source);
            var row = Assert.Single(balance.Rows);
            Assert.Equal(1m, row.RemainingQty);
            Assert.Equal(100m, row.UnpaidAmount);
            Assert.Equal(100m, balance.TotalUnpaidAmount);
        }

        await AssertBalanceAsync(CustomerBalanceSources.Live);

        await _db.BookingService().ConfirmAsync(actor, appointment.Id);
        await AssertBalanceAsync(CustomerBalanceSources.Live);

        // موعد قديم قبل فصل المصدر: مسعّر بوقت وبقي manual بعد 0322.
        await SqlAsync("UPDATE bookings SET source = 'manual' WHERE id = @id",
            new { id = appointment.Id });
        await AssertBalanceAsync(CustomerBalanceSources.Live);

        // شاشة حجز موعد ما زالت تعرضه كما هو.
        var appointments = await _db.BookingService().ListAsync(actor, new BookingFilter
        {
            BranchIds = new List<Guid> { branch }, AppointmentOnly = true,
            CustomerId = customer.Id
        }, new Ubp.Core.Paging.PageRequest { PageSize = 25 });
        Assert.Contains(appointments.Items, b => b.Id == appointment.Id);

        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id);
        await AssertBalanceAsync(CustomerBalanceSources.CloseSnapshot);

        // لقطة قديمة قبل الإصلاح تحوي سطر الموعد: لا يُعرض ولا يدخل الإجمالي.
        var appointmentLineId = await ScalarAsync<Guid>(
            "SELECT id FROM booking_lines WHERE booking_id = @id",
            new { id = appointment.Id });
        await SqlAsync("""
            INSERT INTO shift_customer_balance_snapshot_lines
                (id, snapshot_id, booking_id, booking_no, booking_date,
                 booking_line_id, item_id, item_code, item_name, unit_price,
                 remaining_qty, uncollected_amount, overpaid_amount,
                 due_to_customer, unpaid_amount)
            SELECT gen_random_uuid(), h.id, @bookingId, NULL, @date,
                   @lineId, @itemId, 'SBA-SV', 'خدمة رصيد بلا مواعيد', 50,
                   3, 150, 0, 0, 150
            FROM shift_customer_balance_snapshots h
            WHERE h.shift_id = @shiftId AND h.customer_id = @customerId
              AND h.is_current
            """, new
        {
            bookingId = appointment.Id, date = start.Date, lineId = appointmentLineId,
            itemId = item.Id, shiftId = shift.Id, customerId = customer.Id
        });
        await AssertBalanceAsync(CustomerBalanceSources.CloseSnapshot);
    }

    private static async Task SqlAsync(string sql, object args)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync(sql, args);
    }

    private static async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<T>(sql, args);
    }
}
