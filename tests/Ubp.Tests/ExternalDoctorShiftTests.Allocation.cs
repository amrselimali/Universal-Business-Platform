using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>تخصيص دفعة/تسوية الدكتور الخارجي على الحجوزات — 0321.</summary>
public sealed partial class ExternalDoctorShiftTests
{
    private async Task<(Guid BookingId, Guid LineId)> DoctorBookingAsync(
        ActorContext actor, Guid branch, Guid customerId, string suffix,
        decimal quantity, decimal unitPrice, decimal executeQuantity)
    {
        var warehouse = await _db.CreateWarehouseAsync("ED-AW-" + suffix,
            "مخزن تخصيص " + suffix, branch);
        var item = await _db.CreateItemAsync("ED-AIT-" + suffix, "خدمة تخصيص " + suffix);
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync(
                "UPDATE items SET item_type='SERVICE', execution_mode='direct' WHERE id=@id",
                new { id = item.Id });
        }
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customerId,
            Lines = { new BookingLineInput { ItemId = item.Id, UnitId = item.BaseUnitId,
                WarehouseId = warehouse, Quantity = quantity, UnitPrice = unitPrice } }
        });
        await _db.BookingService().ConfirmAsync(actor, booking.Id);
        var line = (await _db.BookingService().GetAsync(actor, booking.Id)).Lines.Single();
        if (executeQuantity > 0)
            await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
            { BookingLineId = line.Id, Quantity = executeQuantity });
        return (booking.Id, line.Id);
    }

    private async Task<decimal> AllocatedAsync(Guid bookingId)
    {
        await using var c = new NpgsqlConnection(TestDb.AdminConnection);
        await c.OpenAsync();
        return await c.ExecuteScalarAsync<decimal>(
            "SELECT COALESCE(SUM(amount),0) FROM booking_payments WHERE booking_id=@id",
            new { id = bookingId });
    }

    [Fact]
    public async Task Close_allocates_advance_and_settlement_across_all_due_screens()
    {
        var actor = await _db.AdminActorAsync();
        var s = await SetupAsync("A1");
        var shift = await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput
        {
            BranchId = s.Branch, NormalShift = false, ExternalDoctorShift = true,
            ExternalDoctorCustomerId = s.Doctor.Id
        });
        var booking = await DoctorBookingAsync(actor, s.Branch, s.Doctor.Id, "A1", 2, 100, 2);
        await _db.BookingCollections().CollectAdvanceAsync(actor, new AdvancePaymentInput
        {
            BranchId = s.Branch, CustomerId = s.Doctor.Id, TreasuryId = s.TreasuryId,
            TreasuryMethodId = s.MethodId, Amount = 50
        });
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>(),
            new ShiftSettlementInput { Mode = ShiftSettlementModes.Doctor });

        Assert.Equal(200m, await AllocatedAsync(booking.BookingId));
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, shift.Id);
        Assert.DoesNotContain(report.Lines, l => l.BookingId == booking.BookingId && l.IsUnpaid);
        Assert.Contains(report.Lines, l => l.BookingId == booking.BookingId &&
            l.PaymentStatus == ShiftPaymentStatuses.Paid);
        var reservations = await _db.Reservations().ListAsync(actor,
            new PageRequest { Page = 1, PageSize = 25 }, s.Doctor.Id, false, null,
            default, null, false);
        Assert.Equal(0m, Assert.Single(reservations.Items,
            r => r.BookingLineId == booking.LineId).UncollectedValue);
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync(
                "UPDATE booking_executions SET status='posted' WHERE booking_id=@id",
                new { id = booking.BookingId });
        }
        var due = await _db.SalesFinance().ListDueCollectionsAsync(actor,
            new DueCollectionsFilter { BranchId = s.Branch, CustomerId = s.Doctor.Id });
        Assert.DoesNotContain(due.Rows, r => r.BookingId == booking.BookingId);
        var balance = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, shift.Id, s.Doctor.Id);
        Assert.Equal(0m, balance!.TotalUnpaidAmount);
    }

    [Fact]
    public async Task Partial_multi_booking_and_fee_allocate_net_without_overpaying()
    {
        var actor = await _db.AdminActorAsync();
        var s = await SetupAsync("A2");
        await _db.TreasuryService().SetCollectionFeeAsync(actor, s.TreasuryId, 10m, null);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput
        {
            BranchId = s.Branch, NormalShift = false, ExternalDoctorShift = true,
            ExternalDoctorCustomerId = s.Doctor.Id
        });
        var first = await DoctorBookingAsync(actor, s.Branch, s.Doctor.Id, "A2a", 1, 100, 1);
        var second = await DoctorBookingAsync(actor, s.Branch, s.Doctor.Id, "A2b", 2, 100, 1);
        // 110 إجمالي بعمولة 10 = صافي 100، والتسوية 100؛ يغطيان 200 بالضبط.
        await _db.BookingCollections().CollectAdvanceAsync(actor, new AdvancePaymentInput
        {
            BranchId = s.Branch, CustomerId = s.Doctor.Id, TreasuryId = s.TreasuryId,
            Amount = 110
        });
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>(),
            new ShiftSettlementInput { Mode = ShiftSettlementModes.Doctor });
        Assert.Equal(100m, await AllocatedAsync(first.BookingId));
        Assert.Equal(100m, await AllocatedAsync(second.BookingId));
    }

    [Fact]
    public async Task Negative_settlement_allocates_only_revenues_and_reopen_does_not_duplicate()
    {
        var actor = await _db.AdminActorAsync();
        var s = await SetupAsync("A3");
        var shift = await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput
        {
            BranchId = s.Branch, NormalShift = false, ExternalDoctorShift = true,
            ExternalDoctorCustomerId = s.Doctor.Id
        });
        var booking = await DoctorBookingAsync(actor, s.Branch, s.Doctor.Id, "A3", 3, 100, 2);
        await _db.BookingCollections().CollectAdvanceAsync(actor, new AdvancePaymentInput
        {
            BranchId = s.Branch, CustomerId = s.Doctor.Id, TreasuryId = s.TreasuryId,
            TreasuryMethodId = s.MethodId, Amount = 250
        });
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>(),
            new ShiftSettlementInput { Mode = ShiftSettlementModes.Doctor });
        Assert.Equal(200m, await AllocatedAsync(booking.BookingId));

        await _db.TreasuryService().ReopenShiftAsync(actor, shift.Id, "اختبار إعادة إغلاق");
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>(),
            new ShiftSettlementInput { Mode = ShiftSettlementModes.Doctor });
        Assert.Equal(200m, await AllocatedAsync(booking.BookingId));
    }

    [Fact]
    public async Task Repair_preview_and_apply_allocates_legacy_shift_and_refreshes_snapshots()
    {
        var actor = await _db.AdminActorAsync();
        var s = await SetupAsync("A4");
        var shift = await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput
        {
            BranchId = s.Branch, NormalShift = false, ExternalDoctorShift = true,
            ExternalDoctorCustomerId = s.Doctor.Id
        });
        var booking = await DoctorBookingAsync(actor, s.Branch, s.Doctor.Id, "A4", 2, 100, 2);
        await _db.BookingCollections().CollectAdvanceAsync(actor, new AdvancePaymentInput
        {
            BranchId = s.Branch, CustomerId = s.Doctor.Id, TreasuryId = s.TreasuryId,
            TreasuryMethodId = s.MethodId, Amount = 50
        });
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>(),
            new ShiftSettlementInput { Mode = ShiftSettlementModes.Doctor });
        // محاكاة شفت قديم قبل 0321: إزالة التخصيص ولقطاته من بيانات الاختبار فقط.
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync(
                "DELETE FROM booking_payments WHERE booking_id=@id",
                new { id = booking.BookingId });
            await c.ExecuteAsync(
                "UPDATE shift_service_status SET is_paid=false, due_amount=200 WHERE shift_id=@id",
                new { id = shift.Id });
        }
        var preview = await _db.TreasuryService()
            .PreviewExternalDoctorSettlementRepairAsync(actor, s.Branch);
        var row = Assert.Single(preview, r => r.ShiftId == shift.Id);
        Assert.True(row.IsEligible);
        Assert.Equal(200m, row.AllocatableAmount);
        var result = await _db.TreasuryService()
            .ApplyExternalDoctorSettlementRepairAsync(actor, s.Branch, new[] { shift.Id });
        Assert.Equal(1, result.ShiftsApplied);
        Assert.Equal(200m, result.AllocatedAmount);
        Assert.Equal(200m, await AllocatedAsync(booking.BookingId));
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, shift.Id);
        Assert.DoesNotContain(report.Lines, l => l.BookingId == booking.BookingId && l.IsUnpaid);
        var balance = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, shift.Id, s.Doctor.Id);
        Assert.Equal(CustomerBalanceSources.RepairSnapshot, balance!.Source);
        Assert.Equal(0m, balance.TotalUnpaidAmount);
        // تطبيق ثانٍ لا يكرر.
        var again = await _db.TreasuryService()
            .ApplyExternalDoctorSettlementRepairAsync(actor, s.Branch, new[] { shift.Id });
        Assert.Equal(0, again.ShiftsApplied);
        Assert.Equal(200m, await AllocatedAsync(booking.BookingId));
    }
}
