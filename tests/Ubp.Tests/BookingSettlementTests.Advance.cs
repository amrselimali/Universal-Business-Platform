using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تحويل رصيد بلصات/كميات إلى دفعة مقدمة غير مخصصة — 0365:
/// يتقفل المتبقي وتضاف قيمته لرصيد العميلة في فرع الحجز بلا سند
/// خزينة وبلا استرداد نقدي، ثم يُستخدم الرصيد كأي إيداع.
/// </summary>
public sealed partial class BookingSettlementTests
{
    [Fact]
    public async Task Settle_to_unallocated_advance_closes_remaining_without_treasury()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("ADV", pay: 200);

        var result = await _db.BookingSettlements().SettleAsync(actor,
            new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id,
                SettlementType = BookingSettlementTypes.UnallocatedAdvance,
                DocDate = DateTime.Today,
                Lines =
                {
                    new BookingSettlementLineInput
                    {
                        BookingId = f.Booking.Id, BookingLineId = f.LineId,
                        ExternalUnitPrice = 50
                    }
                }
            });

        Assert.Equal(100, result.TotalRefund);
        Assert.Equal(3, result.TotalSettledQty);
        Assert.Equal(Guid.Empty, result.VoucherId);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var line = await connection.QuerySingleAsync<(decimal Reserved, decimal Settled)>(
            "SELECT reserved_qty, settled_qty FROM booking_lines WHERE id=@id",
            new { id = f.LineId });
        Assert.Equal(0, line.Reserved);
        Assert.Equal(3, line.Settled);
        var settlement = await connection.QuerySingleAsync<(string Type, Guid? Voucher,
            Guid? Treasury, int CashLines)>("""
            SELECT s.settlement_type, s.voucher_id, s.treasury_id,
                   (SELECT count(*)::int FROM customer_account_settlement_cash_lines c
                    WHERE c.settlement_id = s.id)
            FROM customer_account_settlements s WHERE s.id = @id
            """, new { id = result.SettlementId });
        Assert.Equal(BookingSettlementTypes.UnallocatedAdvance, settlement.Type);
        Assert.Null(settlement.Voucher);
        Assert.Null(settlement.Treasury);
        Assert.Equal(0, settlement.CashLines);
        var movement = await connection.QuerySingleAsync<(decimal Amount, Guid? Voucher)>("""
            SELECT amount, voucher_id FROM customer_unallocated_advance_movements
            WHERE settlement_id = @id AND movement_type = 'deposit'
              AND source_kind = 'settlement_conversion' AND status = 'active'
            """, new { id = result.SettlementId });
        Assert.Equal(100, movement.Amount);
        Assert.Null(movement.Voucher);

        var sheet = await _db.BookingSettlements().GetSheetAsync(actor, f.Branch,
            f.Customer.Id);
        Assert.Equal(100, sheet!.UnallocatedAdvanceAmount);
        Assert.Empty(sheet.Lines);

        var report = await new UnallocatedAdvanceReportRepository(_db.Factory)
            .ListAsync(DateOnly.FromDateTime(DateTime.Today),
                DateOnly.FromDateTime(DateTime.Today), new[] { f.Branch }, null, null);
        var row = Assert.Single(report, r => r.CustomerId == f.Customer.Id);
        Assert.Equal(100, row.NetAmount);
        Assert.Equal(100, row.RemainingAmount);

        // استخدام الرصيد المحوَّل في خدمة جديدة بلا سند قبض: يتخصم
        // من الرصيد ويظهر مدفوعًا على الحجز الجديد.
        var unitId = await connection.ExecuteScalarAsync<Guid>(
            "SELECT base_unit_id FROM items WHERE id = @id", new { id = f.ServiceId });
        var used = await _db.BookingSettlements().SettleAsync(actor,
            new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id,
                SettlementType = BookingSettlementTypes.NewBooking,
                UnallocatedAdvanceUseAmount = 100,
                DocDate = DateTime.Today,
                NewBookingLines =
                {
                    new NewBookingLineInput
                    {
                        ItemId = f.ServiceId, UnitId = unitId, Quantity = 1,
                        UnitPrice = 100
                    }
                }
            });
        Assert.NotNull(used.NewBookingId);
        var after = await _db.BookingSettlements().GetSheetAsync(actor, f.Branch,
            f.Customer.Id);
        Assert.Equal(0, after!.UnallocatedAdvanceAmount);
        var paid = await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(amount), 0) FROM booking_payments
            WHERE booking_id = @id AND voucher_id IS NULL
              AND allocation_kind = 'unallocated_advance'
            """, new { id = used.NewBookingId });
        Assert.Equal(100, paid);
    }
}
