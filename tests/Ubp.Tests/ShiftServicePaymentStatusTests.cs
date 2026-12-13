using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تقرير الشفت — حالة سداد الخدمات المحجوزة (0281):
/// * «غير مسدد» إذا كانت قيمة منفذ/مستهلك الحجز كله أكبر من المدفوع + التسوية،
///   والمستحق المعروض هو المستحق للمنفذ (الفرق) لا كامل متبقي الحجز.
/// * الخدمات غير المسددة تُعرض في قسم الملاحظات أسفل التقرير (اسم العميل، الخدمة،
///   تاريخ الشراء، المستحق) ولا تُضاف لجدول التحصيل/الإيراد.
/// * الحالة تُحسب حيًّا أثناء فتح الشفت وتُجمَّد عند الإغلاق المبدئي.
/// </summary>
public sealed partial class ShiftServicePaymentStatusTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public ShiftServicePaymentStatusTests(TestDb db) => _db = db;

    private async Task<(Guid Branch, Guid CustomerId, Guid ServiceId, Guid BookingId,
        Guid BookingLineId, Guid ShiftId, Item Service)> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("SSP-B" + suffix, "فرع حالة السداد " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("SSP-W" + suffix,
            "مخزن حالة السداد " + suffix, branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "SSP-U" + suffix, NameAr = "وحدة " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "SSP-S" + suffix, NameAr = "خدمة السداد " + suffix,
            ItemType = "SERVICE", DefaultPrice = 100m, BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "SSP-C" + suffix, NameAr = "عميل السداد " + suffix });

        // الشفت يُفتح **قبل** الحجز حتى يدخل الحجز ضمن نافذة الشفت (أُنشئ داخلها).
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });

        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = service.Id, UnitId = unit.Id, WarehouseId = warehouse,
                    Quantity = 5, UnitPrice = 100
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);

        Guid lineId;
        await using (var connection = await _db.Factory.OpenAsync())
            lineId = await connection.ExecuteScalarAsync<Guid>(
                "SELECT id FROM booking_lines WHERE booking_id = @id ORDER BY line_no LIMIT 1",
                new { id = booking.Id });
        return (branch, customer.Id, service.Id, booking.Id, lineId, shift.Id, service);
    }

    private static async Task DeliverAsync(TestDb db, Guid bookingId, decimal qty)
    {
        await using var connection = await db.Factory.OpenAsync();
        await connection.ExecuteAsync(
            "UPDATE booking_lines SET delivered_qty = @qty WHERE booking_id = @id",
            new { qty, id = bookingId });
    }

    /// <summary>العربون جزء من «المسدد» في متبقي الحجز (نفس v_customer_booking_balances).</summary>
    private static async Task SetDepositAsync(TestDb db, Guid bookingId, decimal amount)
    {
        await using var connection = await db.Factory.OpenAsync();
        await connection.ExecuteAsync(
            "UPDATE bookings SET deposit_amount = @amount WHERE id = @id",
            new { amount, id = bookingId });
    }

    private static ShiftUnpaidServiceRow UnpaidRow(ShiftReport report, Guid lineId) =>
        Assert.Single(report.UnpaidServices, l => l.BookingLineId == lineId);

    [Fact]
    public async Task Unpaid_service_is_listed_in_notes_with_due_and_purchase_date()
    {
        var f = await SetupAsync("1");
        await DeliverAsync(_db, f.BookingId, 2);

        var actor = await _db.AdminActorAsync();
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);

        var row = UnpaidRow(report, f.BookingLineId);
        Assert.Equal("عميل السداد 1", row.CustomerName);
        Assert.Equal("خدمة السداد 1", row.ItemName);
        Assert.Equal(3m, row.RemainingQty);              // 5 - 2 منفَّذة
        Assert.Equal(100m, row.UnitPrice);
        Assert.Equal(200m, row.DueAmount);               // المستحق للمنفذ: 2×100 منفذ − 0 مدفوع
        Assert.Equal(DateTime.Today, row.PurchaseDate!.Value.Date);
        // الخدمات غير المسددة لا تُضاف لجدول التحصيل/الإيراد.
        Assert.DoesNotContain(report.Lines, l => l.BookingLineId == f.BookingLineId);

        // آخر موقف عند كل تحميل: السداد الكامل يخرج الخدمة من قائمة غير المسدد.
        await SetDepositAsync(_db, f.BookingId, 500);
        var afterPay = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        Assert.DoesNotContain(afterPay.UnpaidServices, l => l.BookingLineId == f.BookingLineId);
    }

    [Fact]
    public async Task Closing_the_shift_freezes_the_unpaid_services_note()
    {
        var f = await SetupAsync("2");
        await DeliverAsync(_db, f.BookingId, 2);

        var actor = await _db.AdminActorAsync();
        var svc = _db.TreasuryService();
        Assert.NotNull(UnpaidRow(await svc.GetShiftReportAsync(actor, f.ShiftId),
            f.BookingLineId));

        await svc.CloseShiftAsync(actor, f.ShiftId, new List<ShiftCashCountInput>());

        // بعد الإغلاق: سداد كامل لا يغيّر اللقطة المجمَّدة.
        await SetDepositAsync(_db, f.BookingId, 500);
        var frozen = UnpaidRow(await svc.GetShiftReportAsync(actor, f.ShiftId), f.BookingLineId);
        Assert.Equal(200m, frozen.DueAmount);
        Assert.Equal(3m, frozen.RemainingQty);
    }
}
