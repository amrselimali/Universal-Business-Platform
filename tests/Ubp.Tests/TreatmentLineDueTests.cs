using System.Text.Json;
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

    /// <summary>
    /// تقرير الشفت: لقطة ملتقطة قبل الإصلاح لشفت مغلق بانتظار المراجعة
    /// تحمل الجلسة العلاجية «غير مسددة» بمستحق 300، فيُصحح عرضها إلى
    /// مسددة بمستحق صفر ويختفي سطرها من غير المسدد؛ وبعد اعتماد
    /// المراجعة تبقى اللقطة المجمدة كما هي بلا مساس.
    /// </summary>
    [Fact]
    public async Task Pending_review_snapshot_treatment_line_is_corrected_reviewed_is_not()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("TS-B-" + suffix, "فرع شفت العلاجي " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("TS-W-" + suffix,
            "مخزن شفت العلاجي " + suffix, branch);
        var item = await _db.CreateItemAsync("TS-IT-" + suffix, "خدمة شفت العلاجي " + suffix);
        await _db.PostReceiptAsync(item, branch, warehouse, 10, 50);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput
            { Code = "TS-C-" + suffix, NameAr = "عميلة شفت العلاجي " + suffix });

        var employeeId = Guid.CreateVersion7();
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            "INSERT INTO employees (id, code, name_ar) VALUES (@id, @code, @name)",
            new { id = employeeId, code = "TS-E-" + suffix, name = "موظف شفت العلاجي " + suffix });

        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            Lines =
            {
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
        var lineId = await connection.ExecuteScalarAsync<Guid>(
            "SELECT id FROM booking_lines WHERE booking_id = @booking",
            new { booking = booking.Id });
        await connection.ExecuteAsync(
            "UPDATE booking_lines SET delivered_qty = 1 WHERE id = @line",
            new { line = lineId });

        var shiftId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO cashier_shifts
                (id, branch_id, user_id, code, opened_at, closed_at, status,
                 review_status, closed_by)
            VALUES (@id, @branch, @user, @code, now() - interval '1 hour', now(),
                    'closed', 'pending', @user)
            """, new
        {
            id = shiftId, branch, user = actor.UserId, code = "TS-S-" + suffix
        });
        var executionId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO booking_executions
                (id, branch_id, doc_no, execution_date, booking_id, status, shift_id)
            VALUES (@id, @branch, @docNo, CURRENT_DATE, @booking, 'posted', @shift)
            """, new
        {
            id = executionId, branch, docNo = "EX-TS-" + suffix,
            booking = booking.Id, shift = shiftId
        });
        await connection.ExecuteAsync("""
            INSERT INTO booking_execution_lines
                (id, execution_id, booking_line_id, item_id, unit_id, quantity)
            VALUES (@id, @execution, @line, @item, @unit, 1)
            """, new
        {
            id = Guid.CreateVersion7(), execution = executionId, line = lineId,
            item = item.Id, unit = item.BaseUnitId
        });

        // لقطة قديمة قبل الإصلاح: غير مسددة بمستحق 300 في السطر والقسم.
        var snapshot = new ShiftReport
        {
            Shift = new Shift { Id = shiftId, BranchId = branch, Code = "TS-S-" + suffix },
            Lines =
            {
                new ShiftCollectionRow
                {
                    CustomerName = customer.NameAr, CustomerId = customer.Id,
                    Source = "خدمة علاجية", Revenue = 300, Quantity = 1,
                    UnitPrice = 300, BookingLineId = lineId, BookingId = booking.Id,
                    PaymentStatus = ShiftPaymentStatuses.Unpaid, DueAmount = 300
                }
            },
            UnpaidServices =
            {
                new ShiftUnpaidServiceRow
                {
                    BookingLineId = lineId, BookingId = booking.Id,
                    CustomerName = customer.NameAr, DueAmount = 300
                }
            }
        };
        await connection.ExecuteAsync("""
            INSERT INTO shift_report_snapshots
                (id, shift_id, generation, source, schema_version, report_json,
                 is_current, captured_by)
            VALUES (@id, @shift, 1, 'close', 1, @json::jsonb, true, @user)
            """, new
        {
            id = Guid.CreateVersion7(), shift = shiftId,
            json = JsonSerializer.Serialize(snapshot), user = actor.UserId
        });

        var pending = await _db.TreasuryRepo.GetShiftReportAsync(shiftId);
        var pendingLine = Assert.Single(pending.Lines);
        Assert.Equal(ShiftPaymentStatuses.Paid, pendingLine.PaymentStatus);
        Assert.Equal(0m, pendingLine.DueAmount);
        // تحميل العلاجية تحصيل من الموظف: في محصل سطرها وإجمالي الشفت.
        Assert.Equal(300m, pendingLine.Collected);
        Assert.Equal(300m, pending.CollectionsTotal);
        Assert.Empty(pending.UnpaidServices);

        // بعد الاعتماد: اللقطة المجمدة كما هي، لا تصحيح عرض.
        await connection.ExecuteAsync(
            "UPDATE cashier_shifts SET review_status = 'reviewed' WHERE id = @id",
            new { id = shiftId });
        var reviewed = await _db.TreasuryRepo.GetShiftReportAsync(shiftId);
        var reviewedLine = Assert.Single(reviewed.Lines);
        Assert.Equal(ShiftPaymentStatuses.Unpaid, reviewedLine.PaymentStatus);
        Assert.Equal(300m, reviewedLine.DueAmount);
        Assert.Equal(0m, reviewedLine.Collected);
        Assert.Single(reviewed.UnpaidServices);
    }

    /// <summary>
    /// رصيد العميل من زر الشفت: لقطة رصيد ملتقطة قبل الإصلاح لشفت مغلق
    /// بانتظار المراجعة تحمل الجلسة العلاجية غير مسددة 300، فيُصحح
    /// عرضها إلى صفر؛ وبعد اعتماد المراجعة تبقى اللقطة المجمدة كما هي.
    /// </summary>
    [Fact]
    public async Task Pending_review_balance_snapshot_treatment_is_corrected_reviewed_is_not()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("TB-B-" + suffix, "فرع رصيد العلاجي " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("TB-W-" + suffix,
            "مخزن رصيد العلاجي " + suffix, branch);
        var item = await _db.CreateItemAsync("TB-IT-" + suffix, "خدمة رصيد العلاجي " + suffix);
        await _db.PostReceiptAsync(item, branch, warehouse, 10, 50);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput
            { Code = "TB-C-" + suffix, NameAr = "عميلة رصيد العلاجي " + suffix });

        var employeeId = Guid.CreateVersion7();
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            "INSERT INTO employees (id, code, name_ar) VALUES (@id, @code, @name)",
            new { id = employeeId, code = "TB-E-" + suffix, name = "موظف رصيد العلاجي " + suffix });

        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            Lines =
            {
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
        var lineId = await connection.ExecuteScalarAsync<Guid>(
            "SELECT id FROM booking_lines WHERE booking_id = @booking",
            new { booking = booking.Id });
        await connection.ExecuteAsync(
            "UPDATE booking_lines SET delivered_qty = 1 WHERE id = @line",
            new { line = lineId });

        var shiftId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO cashier_shifts
                (id, branch_id, user_id, code, opened_at, closed_at, status,
                 review_status, closed_by)
            VALUES (@id, @branch, @user, @code, now() - interval '1 hour', now(),
                    'closed', 'pending', @user)
            """, new
        {
            id = shiftId, branch, user = actor.UserId, code = "TB-S-" + suffix
        });

        // لقطة رصيد قديمة قبل الإصلاح: غير مسددة بمستحق 300.
        var snapshotId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO shift_customer_balance_snapshots
                (id, shift_id, customer_id, branch_id, customer_name, branch_name,
                 generation, is_current, source, captured_by, total_unpaid)
            VALUES (@id, @shift, @customer, @branch, @customerName, 'فرع',
                    1, true, 'close', @user, 300)
            """, new
        {
            id = snapshotId, shift = shiftId, customer = customer.Id, branch,
            customerName = customer.NameAr, user = actor.UserId
        });
        await connection.ExecuteAsync("""
            INSERT INTO shift_customer_balance_snapshot_lines
                (id, snapshot_id, booking_id, booking_line_id, item_id,
                 item_code, item_name, unit_price, remaining_qty,
                 uncollected_amount, unpaid_amount)
            VALUES (@id, @snapshot, @booking, @line, @item, @itemCode,
                    @itemName, 300, 0, 300, 300)
            """, new
        {
            id = Guid.CreateVersion7(), snapshot = snapshotId,
            booking = booking.Id, line = lineId, item = item.Id,
            itemCode = item.Code, itemName = item.NameAr
        });

        var pending = await _db.TreasuryRepo.GetShiftCustomerBalanceAsync(
            shiftId, customer.Id, actor.UserId);
        Assert.NotNull(pending);
        Assert.Equal(0m, pending!.TotalUnpaidAmount);

        await connection.ExecuteAsync(
            "UPDATE cashier_shifts SET review_status = 'reviewed' WHERE id = @id",
            new { id = shiftId });
        var reviewed = await _db.TreasuryRepo.GetShiftCustomerBalanceAsync(
            shiftId, customer.Id, actor.UserId);
        Assert.NotNull(reviewed);
        Assert.Equal(300m, reviewed!.TotalUnpaidAmount);
    }
}
