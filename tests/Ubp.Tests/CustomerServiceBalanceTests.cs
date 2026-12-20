using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// زر رصيد العميل في تقرير الشفت: رصيد الخدمات في فرع الشفت بنفس منطق شاشة
/// الخدمات المحجوزة — كمية متبقية وعمود «مبالغ غير مسددة» موقّع: موجب لغير
/// المسدد، وصفر للمسدد حتى مع كمية متبقية مدفوعة، وسالب للزيادة المدفوعة فقط.
/// </summary>
public sealed class CustomerServiceBalanceTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public CustomerServiceBalanceTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid Warehouse, Partner Customer,
        Dictionary<string, Account> Chart);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("CB-B-" + suffix, "فرع رصيد عميل " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("CB-W-" + suffix,
            "مخزن رصيد عميل " + suffix, branch);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "CB-C-" + suffix, NameAr = "عميل رصيد " + suffix });
        return new Fixture(branch, warehouse, customer, chart);
    }

    private async Task<Item> ServiceAsync(string suffix)
    {
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "CB-U-" + suffix, NameAr = "وحدة رصيد " + suffix });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "CB-SV-" + suffix, NameAr = "خدمة رصيد " + suffix,
            ItemType = "SERVICE", BaseUnitId = unit.Id,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        await SqlAsync("UPDATE items SET execution_mode = 'direct' WHERE id = @id",
            new { id = item.Id });
        return item;
    }

    private async Task<(Guid BookingId, Guid LineId)> BookingAsync(Fixture f, Item item,
        Guid customerId, decimal quantity, decimal unitPrice, decimal deposit,
        Guid? branchId = null, Guid? warehouseId = null)
    {
        var actor = await _db.AdminActorAsync();
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branchId ?? f.Branch, BookingDate = DateTime.Today,
            CustomerId = customerId,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId,
                    WarehouseId = warehouseId ?? f.Warehouse,
                    Quantity = quantity, UnitPrice = unitPrice
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);
        await SqlAsync("UPDATE bookings SET deposit_amount = @deposit WHERE id = @id",
            new { deposit, id = booking.Id });
        var lineId = await ScalarAsync<Guid>(
            "SELECT id FROM booking_lines WHERE booking_id = @id ORDER BY line_no LIMIT 1",
            new { id = booking.Id });
        return (booking.Id, lineId);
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

    [Fact]
    public async Task Balance_splits_prepaid_due_both_directions_and_overpaid()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("MAIN");
        var prepaid = await ServiceAsync("MAIN-A");
        var due = await ServiceAsync("MAIN-B");
        var both = await ServiceAsync("MAIN-C");
        var overpaid = await ServiceAsync("MAIN-D");

        await BookingAsync(f, prepaid, f.Customer.Id, 10, 10, deposit: 100);
        await BookingAsync(f, due, f.Customer.Id, 5, 20, deposit: 0);
        var bothBooking = await BookingAsync(f, both, f.Customer.Id, 10, 10, deposit: 80);
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = bothBooking.LineId, Quantity = 6 });
        await BookingAsync(f, overpaid, f.Customer.Id, 2, 50, deposit: 120);

        // فرع آخر لنفس العميل والخدمة: لا يدخل رصيد فرع الشفت.
        var otherBranch = await _db.CreateBranchAsync("CB-B-MAIN2", "فرع رصيد آخر");
        var otherWarehouse = await _db.CreateWarehouseAsync("CB-W-MAIN2",
            "مخزن رصيد آخر", otherBranch);
        await BookingAsync(f, prepaid, f.Customer.Id, 1, 10, deposit: 0,
            otherBranch, otherWarehouse);

        var balance = await _db.Reservations().GetCustomerServiceBalanceAsync(
            actor, f.Branch, f.Customer.Id);
        Assert.Equal(f.Customer.NameAr, balance.CustomerName);
        Assert.Equal("فرع رصيد عميل MAIN", balance.BranchName);
        Assert.Equal(4, balance.Rows.Count);

        // مسدد كاملاً وله كمية متبقية مدفوعة 100: «مبالغ غير مسددة» صفر لا سالب.
        var rowA = Assert.Single(balance.Rows, r => r.ItemId == prepaid.Id);
        Assert.Equal((10m, 100m, 0m, 0m, 0m),
            (rowA.RemainingQty, rowA.DueToCustomer, rowA.DueFromCustomer,
             rowA.OverpaidAmount, rowA.UnpaidAmount));
        // غير مسدد: موجب بقيمة غير المحصل.
        var rowB = Assert.Single(balance.Rows, r => r.ItemId == due.Id);
        Assert.Equal((5m, 0m, 100m, 0m, 100m),
            (rowB.RemainingQty, rowB.DueToCustomer, rowB.DueFromCustomer,
             rowB.OverpaidAmount, rowB.UnpaidAmount));
        // مدفوع 80 من قيمة 100 ومنفذ 60 ومتبقٍ 4: غير المسدد 20 موجباً،
        // ولا تُخصم قيمة الكمية المتبقية المدفوعة جزئياً منه.
        var rowC = Assert.Single(balance.Rows, r => r.ItemId == both.Id);
        Assert.Equal((4m, 20m, 20m, 0m, 20m),
            (rowC.RemainingQty, rowC.DueToCustomer, rowC.DueFromCustomer,
             rowC.OverpaidAmount, rowC.UnpaidAmount));
        // زيادة مدفوعة 20 فوق قيمة الحجز وحدها تظهر سالبة، لا قيمة المتبقي كله.
        var rowD = Assert.Single(balance.Rows, r => r.ItemId == overpaid.Id);
        Assert.Equal((2m, 120m, 0m, 20m, -20m),
            (rowD.RemainingQty, rowD.DueToCustomer, rowD.DueFromCustomer,
             rowD.OverpaidAmount, rowD.UnpaidAmount));
        Assert.Equal(240m, balance.TotalDueToCustomer);
        Assert.Equal(120m, balance.TotalDueFromCustomer);
        // الإجمالي الموقّع: 0 + 100 + 20 - 20، بلا خصم كميات متبقية مدفوعة.
        Assert.Equal(100m, balance.TotalUnpaidAmount);

        // تطابق مع شاشة الخدمات المحجوزة لنفس العميل والفرع: الكمية المتبقية
        // وغير المحصل («عليه») لكل خدمة.
        var screen = await _db.Reservations().ListAsync(actor,
            new PageRequest { PageSize = 25 }, f.Customer.Id, onlyRemaining: false,
            branchFilterIds: new[] { f.Branch }, openOnly: true);
        foreach (var row in balance.Rows)
        {
            var lines = screen.Items.Where(r => r.ItemId == row.ItemId).ToList();
            Assert.Equal(row.RemainingQty, lines.Sum(r => r.RemainingQty));
            Assert.Equal(row.DueFromCustomer, lines.Sum(r => r.UncollectedValue));
            // المبلغ الموقّع = غير محصل الشاشة ناقص الزيادة المدفوعة فقط.
            Assert.Equal(lines.Sum(r => r.UncollectedValue) - row.OverpaidAmount,
                row.UnpaidAmount);
        }

        var other = await _db.Reservations().GetCustomerServiceBalanceAsync(
            actor, otherBranch, f.Customer.Id);
        var otherRow = Assert.Single(other.Rows);
        Assert.Equal((1m, 0m, 10m, 10m),
            (otherRow.RemainingQty, otherRow.DueToCustomer,
             otherRow.DueFromCustomer, otherRow.UnpaidAmount));
    }

    [Fact]
    public async Task Customer_without_balance_and_branch_permission()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("NONE");
        var empty = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "CB-C-NONE2", NameAr = "عميل بلا رصيد" });

        var balance = await _db.Reservations().GetCustomerServiceBalanceAsync(
            actor, f.Branch, empty.Id);
        Assert.Empty(balance.Rows);
        Assert.Equal(0m, balance.TotalDueToCustomer);
        Assert.Equal(0m, balance.TotalDueFromCustomer);
        Assert.Equal(0m, balance.TotalUnpaidAmount);

        var otherBranch = await _db.CreateBranchAsync("CB-B-NONE2", "فرع ممنوع");
        var restricted = new ActorContext
        {
            UserId = actor.UserId, Username = actor.Username, Name = actor.Name,
            IsAdmin = false, IsSuperAdmin = false, Language = "ar",
            AllowedBranchIds = new[] { otherBranch }, TraceId = "test-trace"
        };
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.Reservations().GetCustomerServiceBalanceAsync(
                restricted, f.Branch, f.Customer.Id));
    }

    [Fact]
    public async Task Transfer_in_out_balance_and_shift_report_customer_ids()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("TRF");
        var service = await ServiceAsync("TRF");
        var recipient = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "CB-C-TRF2", NameAr = "عميلة مستلمة رصيد" });
        var booking = await BookingAsync(f, service, f.Customer.Id, 5, 100, deposit: 500);

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = f.Branch, Code = "CB-T-TRF", NameAr = "خزينة رصيد تحويل",
            TreasuryType = TreasuryTypes.Cash, AccountId = f.Chart["1101"].Id
        }, actor.UserId);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });

        await _db.ServiceTransferRepo.CreateAsync(new ServiceTransferInput
        {
            BranchId = f.Branch, FromCustomerId = f.Customer.Id, ToCustomerId = recipient.Id,
            DocDate = DateTime.Today,
            Lines =
            {
                new ServiceTransferLineInput
                { FromBookingLineId = booking.LineId, Quantity = 2 }
            }
        }, actor.UserId);

        var source = await _db.Reservations().GetCustomerServiceBalanceAsync(
            actor, f.Branch, f.Customer.Id);
        var sourceRow = Assert.Single(source.Rows);
        Assert.Equal((3m, 300m, 0m, 0m), (sourceRow.RemainingQty,
            sourceRow.DueToCustomer, sourceRow.DueFromCustomer,
            sourceRow.UnpaidAmount));

        var target = await _db.Reservations().GetCustomerServiceBalanceAsync(
            actor, f.Branch, recipient.Id);
        var targetRow = Assert.Single(target.Rows);
        Assert.Equal((2m, 200m, 0m, 0m), (targetRow.RemainingQty,
            targetRow.DueToCustomer, targetRow.DueFromCustomer,
            targetRow.UnpaidAmount));

        // صف بلا عميل: جلسة موظف بلا عميل لا تحمل معرّف عميل فلا زر لها.
        var employee = await _db.MasterData().SaveEmployeeAsync(actor, null, 0,
            new EmployeeInput
            {
                Code = "CB-E-TRF", NameAr = "موظف رصيد تحويل", BranchId = f.Branch,
                Phone = "01111119999", IsServiceExecutor = true
            });
        await SqlAsync("""
            INSERT INTO employee_sessions
                (id, branch_id, shift_id, customer_id, employee_id, employee_name,
                 item_id, item_name, unit_id, quantity, unit_price, net_amount,
                 total_amount, account_id, status)
            VALUES (@id, @branch, @shift, NULL, @employee, 'موظف رصيد تحويل',
                    @item, @itemName, @unit, 1, 10, 10, 10, @account, 'draft')
            """, new
        {
            id = Guid.CreateVersion7(), branch = f.Branch, shift = shift.Id,
            employee = employee.Id, item = service.Id, itemName = service.NameAr,
            unit = service.BaseUnitId, account = f.Chart["1101"].Id
        });

        var report = await _db.TreasuryService().GetShiftReportAsync(actor, shift.Id);
        var transferLines = report.Lines.Where(l => l.Source == "خدمات محولة").ToList();
        Assert.Contains(transferLines, l => l.CustomerId == f.Customer.Id
            && l.Quantity == -2m && l.Collected == -200m);
        Assert.Contains(transferLines, l => l.CustomerId == recipient.Id
            && l.Quantity == 2m && l.Collected == 200m);
        var sessionLines = report.Lines
            .Where(l => l.Source != null && l.Source.StartsWith("جلسة موظف")).ToList();
        Assert.NotEmpty(sessionLines);
        Assert.All(sessionLines, l => Assert.Null(l.CustomerId));
    }
}
