using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حذف سطر التنفيذ فقط لكل الخدمات من «تعديل بيانات الشفت» مع بقاء
/// السداد: الحجز القائم يبقى عليه التخصيص والكمية تعود متبقية،
/// والحجز الملغي يتحول سداده لدفعة مقدمة غير مخصصة بلا حركة خزينة،
/// وجلسة الموظف المرحّلة يُعكس قيدها وتُلغى.
/// </summary>
public sealed class ShiftEditDeleteExecutionLineTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ShiftEditDeleteExecutionLineTests(TestDb db) => _db = db;

    private static string Unique() => Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    private async Task<(Guid Branch, Guid Warehouse, Guid Treasury, Guid Method,
        Dictionary<string, Account> Chart)> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("DL-B-" + suffix, "فرع حذف سطر " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("DL-W-" + suffix,
            "مخزن حذف سطر " + suffix, branch);
        var treasury = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasury, new TreasuryInput
        {
            BranchId = branch, Code = "DL-T-" + suffix, NameAr = "خزينة حذف سطر " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var method = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(method, new TreasuryMethodInput
        { TreasuryId = treasury, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        return (branch, warehouse, treasury, method, chart);
    }

    private async Task<Item> ItemAsync(string suffix, string mode)
    {
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "DL-U-" + suffix, NameAr = "وحدة " + suffix });
        return await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "DL-IT-" + suffix, NameAr = "خدمة " + suffix, ItemType = "SERVICE",
            ExecutionMode = mode, BaseUnitId = unit.Id,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
    }

    [Fact]
    public async Task Reserved_paid_execution_line_deleted_payment_stays_on_booking()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, warehouse, treasury, method, _) = await SetupAsync(suffix);
        var item = await ItemAsync(suffix, ItemExecutionModes.Reserved);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "DL-C-" + suffix, NameAr = "عميلة " + suffix });
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        { Code = "DL-E-" + suffix, NameAr = "منفذ " + suffix, IsSeller = true }, actor.UserId);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = branch, CustomerId = customer.Id, WarehouseId = warehouse,
            DocDate = DateTime.Today,
            Lines = { new PosLineInput { ItemId = item.Id, UnitId = item.BaseUnitId,
                Quantity = 2, UnitPrice = 100 } },
            Payments = { new PosPaymentInput { TreasuryId = treasury,
                TreasuryMethodId = method, Amount = 200 } }
        });
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var bookingLineId = await connection.ExecuteScalarAsync<Guid>("""
            SELECT bl.id FROM booking_lines bl JOIN bookings b ON b.id = bl.booking_id
            WHERE b.customer_id = @customer ORDER BY bl.created_at DESC LIMIT 1
            """, new { customer = customer.Id });
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = bookingLineId, Quantity = 1, EmployeeId = employeeId });
        var row = Assert.Single(await _db.ShiftEdit().ListAsync(actor, shift.Id),
            l => l.EntityType == "booking_execution");
        Assert.True(row.CanDelete);
        Assert.False(row.IsDirectExecution);

        await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = shift.Id, EntityType = "booking_execution", DocId = row.DocId,
            LineId = row.LineId, KeepPayment = true
        });

        Assert.Equal(0m, await connection.ExecuteScalarAsync<decimal>(
            "SELECT delivered_qty FROM booking_lines WHERE id = @id",
            new { id = bookingLineId }));
        Assert.Equal(200m, await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(amount),0) FROM booking_payments bp
            JOIN booking_lines bl ON bl.booking_id = bp.booking_id WHERE bl.id = @id
            """, new { id = bookingLineId }));
        Assert.False(await connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM vouchers WHERE receipt_type = 'REVERSAL' " +
            "AND branch_id = @branch)", new { branch }));
    }

    [Fact]
    public async Task Direct_line_on_cancelled_booking_converts_payment_to_unallocated()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, warehouse, treasury, method, _) = await SetupAsync(suffix);
        var item = await ItemAsync(suffix, ItemExecutionModes.Direct);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "DL-C-" + suffix, NameAr = "عميلة " + suffix });
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = branch, CustomerId = customer.Id, WarehouseId = warehouse,
            DocDate = DateTime.Today,
            Lines = { new PosLineInput { ItemId = item.Id, UnitId = item.BaseUnitId,
                Quantity = 1, UnitPrice = 100 } },
            Payments = { new PosPaymentInput { TreasuryId = treasury,
                TreasuryMethodId = method, Amount = 100 } }
        });
        var row = Assert.Single(await _db.ShiftEdit().ListAsync(actor, shift.Id),
            l => l.EntityType == "booking_execution");
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync("""
            UPDATE bookings SET status = 'cancelled'
            WHERE id = (SELECT booking_id FROM booking_executions WHERE id = @id)
            """, new { id = row.DocId });

        await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = shift.Id, EntityType = "booking_execution", DocId = row.DocId,
            LineId = row.LineId, KeepPayment = true
        });

        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM booking_payments bp
            JOIN booking_executions be ON be.booking_id = bp.booking_id WHERE be.id = @id
            """, new { id = row.DocId }));
        Assert.Equal(100m, await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(amount),0) FROM customer_unallocated_advance_movements
            WHERE branch_id = @branch AND customer_id = @customer AND status = 'active'
            """, new { branch, customer = customer.Id }));
        Assert.False(await connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM vouchers WHERE receipt_type = 'REVERSAL' " +
            "AND branch_id = @branch)", new { branch }));
    }

    [Fact]
    public async Task Posted_employee_session_deleted_by_reversal()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await TreasuryFixtures.MapDefaultsAsync(_db, actor, chart);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeeSessions,
            chart["1150"].Id);
        var branch = await _db.CreateBranchAsync("DL-B-" + suffix, "فرع جلسة " + suffix);
        var employee = await _db.MasterData().SaveEmployeeAsync(actor, null, 0,
            new EmployeeInput
            {
                Code = "DL-E-" + suffix, NameAr = "موظف جلسة " + suffix, BranchId = branch,
                Phone = "0100000" + suffix[..4], JobTitle = "منفذ", IsServiceExecutor = true
            });
        var item = await ItemAsync(suffix, ItemExecutionModes.Reserved);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        var session = await _db.EmployeeSessions().CreateAsync(actor, new EmployeeSessionInput
        {
            BranchId = branch, EmployeeId = employee.Id, ItemId = item.Id, Quantity = 1,
            UnitPrice = 200, DocDate = DateTime.Today, CartToken = Guid.CreateVersion7()
        });
        await _db.TreasuryRepo.CloseShiftAsync(shift.Id, null, null, actor.UserId, false);
        await _db.TreasuryService().ReviewShiftAsync(actor, shift.Id);
        var row = Assert.Single(await _db.ShiftEdit().ListAsync(actor, shift.Id),
            l => l.EntityType == "employee_session");
        Assert.True(row.CanDelete);

        await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = shift.Id, EntityType = "employee_session", DocId = row.DocId,
            LineId = row.LineId, KeepPayment = true
        });

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal("cancelled", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM employee_sessions WHERE id = @id", new { id = session.Id }));
        Assert.True(await connection.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM journal_entries
                           WHERE source_type = 'review_adjustment' AND source_id = @id)
            """, new { id = session.Id }));
    }
}
