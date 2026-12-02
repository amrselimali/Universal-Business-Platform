using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تصحيح سعر خدمة محجوزة **بعد** التثبيت/الاعتماد: يعدّل سعر بند الحجز ويُرحّل
/// قيد تسوية مستقلًا بالفرق (عميل ↔ إيراد) بغض النظر عن حالة الشفت — 0237.
/// </summary>
public sealed class BookingPriceAdjustmentTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public BookingPriceAdjustmentTests(TestDb db) => _db = db;

    [Fact]
    public async Task Price_correction_posts_independent_settlement_entries()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BPA-B1", "فرع تصحيح السعر");
        var warehouse = await _db.CreateWarehouseAsync("BPA-W1", "مخزن تصحيح السعر", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "BPA-U1", NameAr = "وحدة تصحيح السعر" });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "BPA-SV1", NameAr = "خدمة تصحيح السعر", ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "BPA-C1", NameAr = "عميل تصحيح السعر" });

        var bookings = _db.BookingService();
        var booking = await bookings.CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = new DateTime(2026, 6, 10), CustomerId = customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = service.Id, UnitId = service.BaseUnitId, WarehouseId = warehouse,
                    Quantity = 2, UnitPrice = 150
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);
        var line = (await bookings.GetAsync(actor, booking.Id)).Lines.Single();
        Assert.Equal(300m, line.TotalAmount);

        // زيادة السعر: 150 ⇒ 175 (الفرق +50) — قيد مستقل مدين عميل / دائن إيراد.
        var up = await bookings.AdjustLinePriceAsync(actor, new BookingPriceAdjustmentInput
        {
            BookingId = booking.Id, LineId = line.Id, NewUnitPrice = 175,
            Reason = "خطأ في تسعير الخدمة", AdjustedAt = new DateTime(2026, 6, 11)
        });
        Assert.StartsWith("BPA", up.DocNo);
        Assert.Equal(150m, up.OldUnitPrice);
        Assert.Equal(175m, up.NewUnitPrice);
        Assert.Equal(350m, up.NewTotal);
        Assert.Equal(50m, up.DiffAmount);
        Assert.NotNull(up.JournalEntryId);

        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            var lines = (await connection.QueryAsync<(string Code, decimal Debit, decimal Credit)>(
                """
                SELECT a.code, l.debit, l.credit FROM journal_entry_lines l
                JOIN accounts a ON a.id = l.account_id
                WHERE l.entry_id = @id ORDER BY l.line_no
                """, new { id = up.JournalEntryId })).ToList();
            Assert.Equal(2, lines.Count);
            Assert.Equal(chart["1110"].Code, lines[0].Code);
            Assert.Equal(50m, lines[0].Debit);
            Assert.Equal(chart["4100"].Code, lines[1].Code);
            Assert.Equal(50m, lines[1].Credit);

            Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
                "SELECT status FROM journal_entries WHERE id = @id", new { id = up.JournalEntryId }));
            Assert.Equal(175m, await connection.ExecuteScalarAsync<decimal>(
                "SELECT unit_price FROM booking_lines WHERE id = @id", new { id = line.Id }));
            Assert.Equal(350m, await connection.ExecuteScalarAsync<decimal>(
                "SELECT total_amount FROM bookings WHERE id = @id", new { id = booking.Id }));
            Assert.Equal(50m, await connection.ExecuteScalarAsync<decimal>(
                "SELECT diff_amount FROM booking_price_adjustments WHERE id = @id",
                new { id = up.Id }));

            // كشف حساب العميل يعكس الفرق (مدين 50).
            Assert.Equal(50m, await connection.ExecuteScalarAsync<decimal>(
                "SELECT COALESCE(SUM(debit - credit), 0) FROM party_balances " +
                "WHERE party_type = 'C' AND party_id = @id", new { id = customer.Id }));
        }
    }

    [Fact]
    public async Task Correction_requires_reason_and_rejects_invalid_values_and_cancelled_booking()
    {
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BPA-B2", "فرع رفض التصحيح");
        var warehouse = await _db.CreateWarehouseAsync("BPA-W2", "مخزن رفض التصحيح", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "BPA-U2", NameAr = "وحدة رفض التصحيح" });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "BPA-SV2", NameAr = "خدمة رفض التصحيح", ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "BPA-C2", NameAr = "عميل رفض التصحيح" });

        var bookings = _db.BookingService();
        var booking = await bookings.CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = new DateTime(2026, 6, 20), CustomerId = customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = service.Id, UnitId = service.BaseUnitId, WarehouseId = warehouse,
                    Quantity = 1, UnitPrice = 100
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);
        var line = (await bookings.GetAsync(actor, booking.Id)).Lines.Single();

        // سبب إلزامي وسعر غير سالب.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            bookings.AdjustLinePriceAsync(actor, new BookingPriceAdjustmentInput
            {
                BookingId = booking.Id, LineId = line.Id, NewUnitPrice = 120, Reason = " "
            }));
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            bookings.AdjustLinePriceAsync(actor, new BookingPriceAdjustmentInput
            {
                BookingId = booking.Id, LineId = line.Id, NewUnitPrice = -1, Reason = "سالب"
            }));

        // حجز ملغى لا يُصحَّح سعره.
        await _db.BookingRepo.CancelAsync(booking.Id, "إلغاء اختبار", actor.UserId);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            bookings.AdjustLinePriceAsync(actor, new BookingPriceAdjustmentInput
            {
                BookingId = booking.Id, LineId = line.Id, NewUnitPrice = 120,
                Reason = "بعد الإلغاء"
            }));
    }
}
