using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تحويل الخدمات كنقل رصيد مدفوع — 0315: كمية موجبة مستهلكة عند الأصلية
/// وسالبة عند المستلمة، وتحصيل منقول سالب/موجب بلا خزينة، ولا إيراد عند
/// التحويل نفسه؛ الإيراد عند التنفيذ فقط.
/// </summary>
public sealed partial class ServiceTransferPaidBalanceTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ServiceTransferPaidBalanceTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid Warehouse, Item Service, Partner From,
        Partner To, Partner Third, Guid BookingId, Guid BookingLineId, Guid ShiftId,
        Guid TreasuryId, Guid MethodId, Guid EmployeeId, Dictionary<string, Account> Chart);

    private async Task<Fixture> SetupAsync(string suffix, decimal quantity = 5,
        decimal unitPrice = 100, decimal deposit = 500, decimal discount = 0,
        Guid? taxId = null, string operationType = ServiceOperationTypes.Normal,
        bool openShift = true, DateTimeOffset? expiresAt = null)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("TP-B-" + suffix, "فرع رصيد منقول " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("TP-W-" + suffix,
            "مخزن رصيد منقول " + suffix, branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "TP-U-" + suffix, NameAr = "وحدة رصيد منقول " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "TP-SV-" + suffix, NameAr = "خدمة رصيد منقول " + suffix,
            ItemType = "SERVICE", BaseUnitId = unit.Id,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        await ExecuteSqlAsync("UPDATE items SET execution_mode = 'direct' WHERE id = @id",
            new { id = service.Id });
        var from = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "TP-C1-" + suffix, NameAr = "عميلة أصلية " + suffix });
        var to = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "TP-C2-" + suffix, NameAr = "عميلة مستلمة " + suffix });
        var third = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "TP-C3-" + suffix, NameAr = "عميلة ثالثة " + suffix });
        var employee = await _db.MasterData().SaveEmployeeAsync(actor, null, 0, new EmployeeInput
        {
            Code = "TP-E-" + suffix, NameAr = "موظف رصيد منقول " + suffix, BranchId = branch,
            Phone = "0111111" + suffix.PadLeft(4, '0'), IsServiceExecutor = true
        });

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "TP-T-" + suffix, NameAr = "خزينة رصيد منقول " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        {
            TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي",
            MethodType = PaymentMethodTypes.Cash
        }, actor.UserId);

        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = from.Id,
            ExpiresAt = expiresAt,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = service.Id, UnitId = unit.Id, WarehouseId = warehouse,
                    Quantity = quantity, UnitPrice = unitPrice, DiscountPercent = discount,
                    TaxId = taxId, OperationType = operationType
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);
        await ExecuteSqlAsync("UPDATE bookings SET deposit_amount = @deposit WHERE id = @id",
            new { deposit, id = booking.Id });
        var lineId = await ScalarAsync<Guid>(
            "SELECT id FROM booking_lines WHERE booking_id = @id ORDER BY line_no LIMIT 1",
            new { id = booking.Id });
        var shiftId = openShift
            ? (await _db.TreasuryService().OpenShiftAsync(actor,
                new ShiftInput { NormalShift = true, BranchId = branch })).Id
            : Guid.Empty;
        return new Fixture(branch, warehouse, service, from, to, third, booking.Id, lineId,
            shiftId, treasuryId, methodId, employee.Id, chart);
    }

    private async Task<ServiceTransfer> TransferAsync(Fixture f, Guid fromCustomer,
        Guid toCustomer, Guid fromLine, decimal quantity)
    {
        var actor = await _db.AdminActorAsync();
        return await _db.ServiceTransferRepo.CreateAsync(new ServiceTransferInput
        {
            BranchId = f.Branch, FromCustomerId = fromCustomer, ToCustomerId = toCustomer,
            DocDate = DateTime.Today,
            Lines = { new ServiceTransferLineInput { FromBookingLineId = fromLine, Quantity = quantity } }
        }, actor.UserId);
    }

    private static async Task ExecuteSqlAsync(string sql, object args)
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

    private static async Task<(decimal Total, decimal Paid, decimal Remaining)> BalanceAsync(
        Guid bookingId)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.QuerySingleAsync<(decimal Total, decimal Paid, decimal Remaining)>(
            "SELECT total_amount AS Total, paid_amount AS Paid, remaining_amount AS Remaining " +
            "FROM v_customer_booking_balances WHERE booking_id = @id", new { id = bookingId });
    }

    private static async Task<Guid> TargetLineAsync(ServiceTransfer transfer) =>
        await ScalarAsync<Guid>(
            "SELECT id FROM booking_lines WHERE booking_id = @id ORDER BY line_no LIMIT 1",
            new { id = transfer.TargetBookingId!.Value });

    private async Task CloseAndReviewAsync(Fixture f)
    {
        var actor = await _db.AdminActorAsync();
        await _db.TreasuryService().CloseShiftAsync(actor, f.ShiftId,
            new List<ShiftCashCountInput>());
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);
    }

    [Fact]
    public async Task Unpaid_partial_executed_and_settled_balances_limit_transfer()
    {
        var unpaid = await SetupAsync("UNPAID", deposit: 0);
        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            TransferAsync(unpaid, unpaid.From.Id, unpaid.To.Id, unpaid.BookingLineId, 1));
        Assert.Equal("validation.transfer_paid_balance_exceeds", error.Code);
        Assert.Equal("0.00", error.Args["available"]);

        var partial = await SetupAsync("PART", deposit: 300);
        var first = await TransferAsync(partial, partial.From.Id, partial.To.Id,
            partial.BookingLineId, 2);
        Assert.Equal((200m, 200m, 0m), await BalanceAsync(first.TargetBookingId!.Value));
        Assert.Equal((500m, 100m, 200m), await BalanceAsync(partial.BookingId));
        error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            TransferAsync(partial, partial.From.Id, partial.Third.Id, partial.BookingLineId, 2));
        Assert.Equal("100.00", error.Args["available"]);
        Assert.Equal("200.00", error.Args["requested"]);

        var actor = await _db.AdminActorAsync();
        var executed = await SetupAsync("EXEC", deposit: 400);
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = executed.BookingLineId, Quantity = 2 });
        error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            TransferAsync(executed, executed.From.Id, executed.To.Id, executed.BookingLineId, 3));
        Assert.Equal("200.00", error.Args["available"]);
        await TransferAsync(executed, executed.From.Id, executed.To.Id, executed.BookingLineId, 2);

        var settled = await SetupAsync("SETL", deposit: 400);
        await ExecuteSqlAsync("""
            UPDATE bookings SET settled_amount = 200 WHERE id = @id;
            UPDATE booking_lines SET settled_qty = 2, reserved_qty = 3 WHERE booking_id = @id
            """, new { id = settled.BookingId });
        error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            TransferAsync(settled, settled.From.Id, settled.To.Id, settled.BookingLineId, 3));
        Assert.Equal("200.00", error.Args["available"]);
    }

    [Fact]
    public async Task Sequential_transfer_to_third_customer_cannot_reuse_paid_balance()
    {
        var f = await SetupAsync("SEQ", deposit: 500);
        var first = await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 2);
        var firstTargetLine = await TargetLineAsync(first);
        var second = await TransferAsync(f, f.To.Id, f.Third.Id, firstTargetLine, 1);
        Assert.Equal((500m, 300m, 0m), await BalanceAsync(f.BookingId));
        Assert.Equal((200m, 100m, 0m), await BalanceAsync(first.TargetBookingId!.Value));
        Assert.Equal((100m, 100m, 0m), await BalanceAsync(second.TargetBookingId!.Value));
        // الكمية المتبقية لدى المستلمة ما زال يقابلها رصيد مدفوع 100 فيمكن نقلها،
        // وبعدها لا كمية ولا رصيد قابل لإعادة الاستخدام لديها.
        var third = await TransferAsync(f, f.To.Id, f.Third.Id, firstTargetLine, 1);
        Assert.Equal((200m, 0m, 0m), await BalanceAsync(first.TargetBookingId!.Value));
        Assert.Equal((100m, 100m, 0m), await BalanceAsync(third.TargetBookingId!.Value));
        Assert.Empty(await _db.ServiceTransferRepo.ListAvailableAsync(f.Branch, f.To.Id));
    }

    [Fact]
    public async Task Tax_discount_expiry_and_gift_are_preserved_without_revenue_entry()
    {
        var actor = await _db.AdminActorAsync();
        var tax = await _db.MasterData().SaveTaxAsync(actor, null, 0, new TaxInput
        { Code = "TP-VAT", NameAr = "ضريبة رصيد منقول", Rate = 14m });
        var expires = DateTimeOffset.UtcNow.AddDays(30);
        var f = await SetupAsync("TAX", quantity: 10, unitPrice: 100, deposit: 1026,
            discount: 10, taxId: tax.Id, expiresAt: expires);
        var draft = await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 2.5m);
        Assert.Equal(256.50m, draft.TotalAmount);
        var targetLine = await TargetLineAsync(draft);
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            var row = await connection.QuerySingleAsync<(decimal Net, decimal Tax,
                decimal Total, DateTimeOffset? ExpiresAt)>(
                "SELECT l.net_amount AS Net, l.tax_amount AS Tax, l.total_amount AS Total, " +
                "b.expires_at AS ExpiresAt FROM booking_lines l " +
                "JOIN bookings b ON b.id = l.booking_id WHERE l.id = @id",
                new { id = targetLine });
            Assert.Equal(225m, row.Net);
            Assert.Equal(31.50m, row.Tax);
            Assert.Equal(256.50m, row.Total);
            Assert.Equal(expires.Date, row.ExpiresAt!.Value.Date);
        }

        var gift = await SetupAsync("GIFT", quantity: 2, unitPrice: 0, deposit: 0,
            operationType: ServiceOperationTypes.Gift);
        var giftDraft = await TransferAsync(gift, gift.From.Id, gift.To.Id,
            gift.BookingLineId, 2);
        Assert.Equal(0m, giftDraft.TotalAmount);
        var posted = await _db.ServiceTransferRepo.PostAsync(giftDraft.Id, actor.UserId);
        Assert.Null(posted.JournalEntryId);
        Assert.Equal((0m, 0m, 0m), await BalanceAsync(giftDraft.TargetBookingId!.Value));
    }
}
