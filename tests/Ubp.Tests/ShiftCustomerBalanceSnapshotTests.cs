using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// لقطة رصيد عملاء تقرير الشفت (0318): تُحفظ لحظة الإغلاق داخل معاملته فلا
/// تتغير بحركات لاحقة، والمفتوح حي، وإعادة الفتح جيل سابق بلا حذف وإعادة
/// الإغلاق جيل جديد، والشفت القديم بلا لقطة يحفظ الرصيد الحالي عند أول فتح
/// لتقريره ثم يثبت، بلا تكرار عند فتح متزامن.
/// </summary>
public sealed class ShiftCustomerBalanceSnapshotTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ShiftCustomerBalanceSnapshotTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid Warehouse, Partner Customer,
        Dictionary<string, Account> Chart, Guid ShiftId);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("SB-B-" + suffix, "فرع لقطة رصيد " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("SB-W-" + suffix,
            "مخزن لقطة رصيد " + suffix, branch);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "SB-C-" + suffix, NameAr = "عميل لقطة " + suffix });
        await _db.TreasuryRepo.CreateTreasuryAsync(Guid.CreateVersion7(),
            new TreasuryInput
            {
                BranchId = branch, Code = "SB-T-" + suffix,
                NameAr = "خزينة لقطة " + suffix, TreasuryType = TreasuryTypes.Cash,
                AccountId = chart["1101"].Id
            }, actor.UserId);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        return new Fixture(branch, warehouse, customer, chart, shift.Id);
    }

    private async Task<Item> ServiceAsync(string suffix)
    {
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "SB-U-" + suffix, NameAr = "وحدة لقطة " + suffix });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "SB-SV-" + suffix, NameAr = "خدمة لقطة " + suffix,
            ItemType = "SERVICE", BaseUnitId = unit.Id,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        await SqlAsync("UPDATE items SET execution_mode = 'direct' WHERE id = @id",
            new { id = item.Id });
        return item;
    }

    private async Task<(Guid BookingId, Guid LineId)> BookingAsync(
        Fixture f, Item item, Guid customerId, decimal quantity,
        decimal unitPrice, decimal deposit)
    {
        var actor = await _db.AdminActorAsync();
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = f.Branch, BookingDate = DateTime.Today,
            CustomerId = customerId,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId,
                    WarehouseId = f.Warehouse, Quantity = quantity,
                    UnitPrice = unitPrice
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
    public async Task Close_snapshot_matches_live_then_ignores_later_movements()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("CLOSE");
        var service = await ServiceAsync("CLOSE");
        var booking = await BookingAsync(f, service, f.Customer.Id, 10, 10, deposit: 80);
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = booking.LineId, Quantity = 6 });

        // عميل ثانٍ بلا رصيد: تنفيذ كامل مسدد — لقطة فارغة تميز الصفر.
        var empty = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "SB-C-CLOSE2", NameAr = "عميل لقطة فارغة" });
        var emptyBooking = await BookingAsync(f, service, empty.Id, 2, 50, deposit: 100);
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = emptyBooking.LineId, Quantity = 2 });

        var live = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, f.ShiftId, f.Customer.Id);
        Assert.Equal(CustomerBalanceSources.Live, live.Source);
        Assert.Equal(20m, live.TotalUnpaidAmount);

        await _db.TreasuryService().CloseShiftAsync(actor, f.ShiftId);

        var snapshot = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, f.ShiftId, f.Customer.Id);
        Assert.Equal(CustomerBalanceSources.CloseSnapshot, snapshot.Source);
        Assert.Equal(1, snapshot.Generation);
        Assert.NotNull(snapshot.CapturedAt);
        Assert.Equal(live.TotalUnpaidAmount, snapshot.TotalUnpaidAmount);
        Assert.Equal(live.Rows.Single().RemainingQty,
            snapshot.Rows.Single().RemainingQty);

        var emptySnapshot = await _db.TreasuryService()
            .GetShiftCustomerBalanceAsync(actor, f.ShiftId, empty.Id);
        Assert.Equal(CustomerBalanceSources.CloseSnapshot, emptySnapshot.Source);
        Assert.Empty(emptySnapshot.Rows);
        Assert.Equal(0m, emptySnapshot.TotalUnpaidAmount);

        // تحصيل/تنفيذ لاحق بعد الإغلاق لا يغير اللقطة المعروضة.
        await SqlAsync("UPDATE bookings SET deposit_amount = 0 WHERE id = @id",
            new { id = booking.BookingId });
        var after = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, f.ShiftId, f.Customer.Id);
        Assert.Equal(20m, after.TotalUnpaidAmount);
        Assert.Equal(4m, after.Rows.Single().RemainingQty);

        // إعادة الفتح: عرض حي بالرصيد الجديد، واللقطة جيل سابق محفوظ.
        await _db.TreasuryService().ReopenShiftAsync(actor, f.ShiftId, "فحص لقطة");
        var reopened = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, f.ShiftId, f.Customer.Id);
        Assert.Equal(CustomerBalanceSources.Live, reopened.Source);
        Assert.Equal(100m, reopened.TotalUnpaidAmount);
        Assert.Equal(1, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM shift_customer_balance_snapshots
            WHERE shift_id = @id AND customer_id = @customer AND NOT is_current
            """, new { id = f.ShiftId, customer = f.Customer.Id }));

        // إعادة الإغلاق: جيل جديد بالرصيد الحالي، والسابق للتتبع لا العرض.
        await _db.TreasuryService().CloseShiftAsync(actor, f.ShiftId);
        var second = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, f.ShiftId, f.Customer.Id);
        Assert.Equal(2, second.Generation);
        Assert.Equal(100m, second.TotalUnpaidAmount);
        Assert.Equal(2, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM shift_customer_balance_snapshots
            WHERE shift_id = @id AND customer_id = @customer
            """, new { id = f.ShiftId, customer = f.Customer.Id }));
    }

    [Fact]
    public async Task Legacy_shift_captures_current_on_first_report_open_then_freezes()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("LEGACY");
        var service = await ServiceAsync("LEGACY");
        // زيادة مدفوعة فوق قيمة الحجز تظهر سالبة في اللقطة أيضاً.
        var booking = await BookingAsync(f, service, f.Customer.Id, 2, 50, deposit: 120);
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = booking.LineId, Quantity = 1 });
        await _db.TreasuryService().CloseShiftAsync(actor, f.ShiftId);

        // محاكاة شفت قديم قبل الميزة: لا لقطة له.
        await SqlAsync(
            "DELETE FROM shift_customer_balance_snapshots WHERE shift_id = @id",
            new { id = f.ShiftId });

        // أول فتح للتقرير يحفظ الرصيد الحالي مرتبطاً بالشفت.
        await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var snapshot = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, f.ShiftId, f.Customer.Id);
        Assert.Equal(CustomerBalanceSources.LegacySnapshot, snapshot.Source);
        Assert.NotNull(snapshot.CapturedAt);
        Assert.Equal(-20m, snapshot.TotalUnpaidAmount);
        var capturedAt = snapshot.CapturedAt;

        // حركة لاحقة وفتح ثانٍ: لا تتغير اللقطة ولا تنشأ واحدة جديدة.
        await SqlAsync("UPDATE bookings SET deposit_amount = 0 WHERE id = @id",
            new { id = booking.BookingId });
        await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var after = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, f.ShiftId, f.Customer.Id);
        Assert.Equal(-20m, after.TotalUnpaidAmount);
        Assert.Equal(capturedAt, after.CapturedAt);
        Assert.Equal(1, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM shift_customer_balance_snapshots
            WHERE shift_id = @id AND customer_id = @customer
            """, new { id = f.ShiftId, customer = f.Customer.Id }));

        // سباق فتح متزامن بعد حذف اللقطة: حفظ واحد فقط بلا تكرار.
        await SqlAsync(
            "DELETE FROM shift_customer_balance_snapshots WHERE shift_id = @id",
            new { id = f.ShiftId });
        await Task.WhenAll(
            _db.TreasuryRepo.EnsureLegacyShiftBalanceSnapshotAsync(f.ShiftId, actor.UserId),
            _db.TreasuryRepo.EnsureLegacyShiftBalanceSnapshotAsync(f.ShiftId, actor.UserId));
        Assert.Equal(1, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM shift_customer_balance_snapshots
            WHERE shift_id = @id AND customer_id = @customer AND is_current
            """, new { id = f.ShiftId, customer = f.Customer.Id }));
    }

    [Fact]
    public async Task Auto_close_also_captures_snapshot()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("AUTO");
        var service = await ServiceAsync("AUTO");
        var booking = await BookingAsync(f, service, f.Customer.Id, 5, 20, deposit: 0);
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = booking.LineId, Quantity = 5 });

        var closed = await _db.TreasuryService()
            .AutoCloseAsync(DateTimeOffset.UtcNow.AddDays(1));
        Assert.True(closed >= 1);
        var snapshot = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, f.ShiftId, f.Customer.Id);
        Assert.Equal(CustomerBalanceSources.CloseSnapshot, snapshot.Source);
        Assert.Equal(100m, snapshot.TotalUnpaidAmount);
    }
}
