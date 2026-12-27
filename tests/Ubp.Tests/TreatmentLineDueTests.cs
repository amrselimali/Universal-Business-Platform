using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// الجلسة العلاجية محمَّلة على الموظف المسؤول فلا تظهر غير مسددة على
/// العميلة: قيمة السطر العلاجي تُخصم من مستحقه في الخدمات المحجوزة وأرصدة
/// العميلة وتحصيلات مستحقة وسقف التحصيل، دون مساس بقيود العلاج أو جزاء
/// الموظف أو إيراده — 0367.
/// </summary>
public sealed class TreatmentLineDueTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public TreatmentLineDueTests(TestDb db) => _db = db;

    private static string Unique() => Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    [Fact]
    public async Task Treatment_line_shows_no_due_while_normal_line_keeps_its_due()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("TR-B-" + suffix, "فرع العلاجي " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("TR-W-" + suffix,
            "مخزن العلاجي " + suffix, branch);
        var item = await _db.CreateItemAsync("TR-IT-" + suffix, "خدمة العلاجي " + suffix);
        await _db.PostReceiptAsync(item, branch, warehouse, 10, 50);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput
            { Code = "TR-C-" + suffix, NameAr = "عميلة العلاجي " + suffix });

        var employeeId = Guid.CreateVersion7();
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            "INSERT INTO employees (id, code, name_ar) VALUES (@id, @code, @name)",
            new { id = employeeId, code = "TR-E-" + suffix, name = "موظف العلاجي " + suffix });

        // حجز مختلط: سطر عادي 100 وسطر علاجي 300 على الموظف المسؤول.
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, WarehouseId = warehouse,
                    Quantity = 1, UnitPrice = 100
                },
                new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, WarehouseId = warehouse,
                    Quantity = 1, UnitPrice = 300,
                    OperationType = ServiceOperationTypes.Treatment,
                    EmployeeId = employeeId
                }
            }
        });
        await _db.BookingService().ConfirmAsync(actor, booking.Id);

        // العرضان الموحدان: العلاجي مستحقه صفر والعادي 100، ومتبقي الحجز 100.
        var lines = (await connection.QueryAsync<(string OperationType, decimal Treatment,
            decimal Uncollected)>("""
            SELECT l.operation_type, u.treatment_amount, u.uncollected_value
            FROM v_customer_line_paid u
            JOIN booking_lines l ON l.id = u.booking_line_id
            WHERE u.booking_id = @booking
            ORDER BY l.line_no
            """, new { booking = booking.Id })).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal(0m, lines[0].Treatment);
        Assert.Equal(100m, lines[0].Uncollected);
        Assert.Equal(300m, lines[1].Treatment);
        Assert.Equal(0m, lines[1].Uncollected);

        var balances = await connection.QuerySingleAsync<(decimal Treatment,
            decimal Remaining)>("""
            SELECT treatment_amount, remaining_amount
            FROM v_customer_booking_balances WHERE booking_id = @booking
            """, new { booking = booking.Id });
        Assert.Equal(300m, balances.Treatment);
        Assert.Equal(100m, balances.Remaining);

        // رصيد العميلة: غير المسدد 100 فقط، لا 400.
        var balance = await new ReservationRepository(_db.Factory)
            .GetCustomerServiceBalanceAsync(branch, customer.Id);
        Assert.NotNull(balance);
        Assert.Equal(100m, balance!.TotalUnpaidAmount);

        // قائمة التحصيل من نقطة البيع: المتبقي 100 فقط.
        var outstanding = await new BookingCollectionRepository(_db.Factory)
            .ListOutstandingAsync(branch, customer.Id);
        var row = Assert.Single(outstanding, r => r.BookingId == booking.Id);
        Assert.Equal(100m, row.RemainingAmount);

        // تنفيذ العلاجي مرحَّلًا: لا يظهر في تحصيلات مستحقة بمستحق،
        // والمستحق للمنفذ والمتبقي 100 (السطر العادي وحده).
        var treatmentLineId = await connection.ExecuteScalarAsync<Guid>("""
            SELECT id FROM booking_lines
            WHERE booking_id = @booking AND operation_type = 'treatment'
            """, new { booking = booking.Id });
        var executionId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO booking_executions
                (id, branch_id, doc_no, execution_date, booking_id, status)
            VALUES (@id, @branch, @docNo, CURRENT_DATE, @booking, 'posted')
            """, new
        {
            id = executionId, branch, docNo = "EX-TR-" + suffix, booking = booking.Id
        });
        await connection.ExecuteAsync("""
            INSERT INTO booking_execution_lines
                (id, execution_id, booking_line_id, item_id, unit_id, quantity)
            VALUES (@id, @execution, @line, @item, @unit, 1)
            """, new
        {
            id = Guid.CreateVersion7(), execution = executionId, line = treatmentLineId,
            item = item.Id, unit = item.BaseUnitId
        });
        await connection.ExecuteAsync(
            "UPDATE booking_lines SET delivered_qty = 1 WHERE id = @line",
            new { line = treatmentLineId });

        var due = await new SalesFinanceRepository(_db.Factory).ListDueCollectionsAsync(
            new[] { branch }, false,
            new DueCollectionsFilter { CustomerId = customer.Id });
        Assert.DoesNotContain(due.Rows, r => r.BookingId == booking.Id);

        var dueAny = await new SalesFinanceRepository(_db.Factory).ListDueCollectionsAsync(
            new[] { branch }, false,
            new DueCollectionsFilter
            {
                CustomerId = customer.Id,
                Criterion = DueCollectionCriterion.AnyRemainingDue
            });
        var dueRow = Assert.Single(dueAny.Rows, r => r.BookingId == booking.Id);
        Assert.Equal(100m, dueRow.RemainingDue);
        Assert.Equal(0m, dueRow.DueForExecuted);
    }
}
