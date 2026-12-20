using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>قيمة الخدمات المحجوزة بحسب آخر تنفيذ فعّال — 0325.</summary>
public sealed partial class ExternalDoctorShiftTests
{
    private async Task AdjustExecutionPriceAsync(ActorContext actor, Guid shiftId,
        Guid bookingId, string newPrice)
    {
        await using var c = new NpgsqlConnection(TestDb.AdminConnection);
        await c.OpenAsync();
        var execution = await c.QuerySingleAsync<(Guid Id, Guid LineId)>("""
            SELECT be.id AS Id, el.id AS LineId
            FROM booking_executions be
            JOIN booking_execution_lines el ON el.execution_id = be.id
            WHERE be.booking_id = @id AND be.status IN ('draft', 'posted')
              AND NOT COALESCE(be.is_reversed, false)
              AND be.execution_type <> 'REVERSAL'
            ORDER BY be.created_at DESC, el.id DESC
            LIMIT 1
            """, new { id = bookingId });
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = shiftId, EntityType = "booking_execution",
            DocId = execution.Id, LineId = execution.LineId,
            Field = "unit_price", NewValue = newPrice
        });
    }

    private async Task<ReservationRow> ReservationRowAsync(ActorContext actor,
        Guid customerId, Guid bookingLineId)
    {
        var page = await _db.Reservations().ListAsync(actor,
            new PageRequest { Page = 1, PageSize = 25 }, customerId, false, null,
            default, null, false);
        return Assert.Single(page.Items, r => r.BookingLineId == bookingLineId);
    }

    [Fact]
    public async Task Booked_services_value_uses_effective_execution_and_original_remaining()
    {
        var actor = await _db.AdminActorAsync();
        var s = await SetupAsync("S3");
        var shift = await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput
        {
            BranchId = s.Branch, NormalShift = false, ExternalDoctorShift = true,
            ExternalDoctorCustomerId = s.Doctor.Id
        });

        // جزئي: 2 من 10 عدّلت من 100 إلى 50، والمتبقي 8 بسعره الأصلي.
        var partial = await DoctorBookingAsync(actor, s.Branch, s.Doctor.Id, "S3a",
            10, 100, 2);
        await AdjustExecutionPriceAsync(actor, shift.Id, partial.BookingId, "50");
        var partialRow = await ReservationRowAsync(actor, s.Doctor.Id, partial.LineId);
        Assert.Equal(8m, partialRow.RemainingQty);
        Assert.Equal(800m, partialRow.RemainingValue);
        Assert.Equal(100m, partialRow.EffectiveExecutedValue);
        Assert.Equal(900m, partialRow.EffectiveBookingValue);
        Assert.Equal(90m, partialRow.EffectiveUnitPrice);
        Assert.Equal(50m, partialRow.ExecutedUnitPrice);
        Assert.True(partialRow.HasEffectivePriceVariance);

        // متعدد التنفيذات: 2×50 + 3×80 + متبقي 5×100 = 840.
        var multi = await DoctorBookingAsync(actor, s.Branch, s.Doctor.Id, "S3b",
            10, 100, 2);
        await AdjustExecutionPriceAsync(actor, shift.Id, multi.BookingId, "50");
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = multi.LineId, Quantity = 3 });
        await AdjustExecutionPriceAsync(actor, shift.Id, multi.BookingId, "80");
        var multiRow = await ReservationRowAsync(actor, s.Doctor.Id, multi.LineId);
        Assert.Equal(5m, multiRow.RemainingQty);
        Assert.Equal(500m, multiRow.RemainingValue);
        Assert.Equal(340m, multiRow.EffectiveExecutedValue);
        Assert.Equal(840m, multiRow.EffectiveBookingValue);
        Assert.Equal(84m, multiRow.EffectiveUnitPrice);
        Assert.Equal(68m, multiRow.ExecutedUnitPrice);
        Assert.True(multiRow.HasEffectivePriceVariance);

        // بلا تعديل: القيمة وسعر الوحدة كما كانا تماماً.
        var plain = await DoctorBookingAsync(actor, s.Branch, s.Doctor.Id, "S3c",
            3, 40, 1);
        var plainRow = await ReservationRowAsync(actor, s.Doctor.Id, plain.LineId);
        Assert.Equal(40m, plainRow.UnitPrice);
        Assert.Equal(40m, plainRow.EffectiveUnitPrice);
        Assert.Equal(120m, plainRow.EffectiveBookingValue);
        Assert.False(plainRow.HasEffectivePriceVariance);
    }
}
