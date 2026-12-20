using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حصة الدكتور الخارجي غير المستحقة — 0324. حالة BK-2026-000034:
/// قيمة الحجز 350 والتنفيذ الفعّال المعدّل 122.50 هو الصحيح إيراداً
/// وتسوية؛ الفرق 227.50 حصة غير مستحقة تُغلق، لا مصدر ناقص ولا دفعة.
/// </summary>
public sealed partial class ExternalDoctorShiftTests
{
    private async Task<decimal> ClosedShareAsync(Guid bookingId)
    {
        await using var c = new NpgsqlConnection(TestDb.AdminConnection);
        await c.OpenAsync();
        return await c.ExecuteScalarAsync<decimal>(
            "SELECT COALESCE(SUM(amount),0) FROM external_doctor_booking_closures " +
            "WHERE booking_id=@id", new { id = bookingId });
    }

    [Fact]
    public async Task Adjusted_execution_closes_doctor_share_without_changing_revenue()
    {
        var actor = await _db.AdminActorAsync();
        var s = await SetupAsync("S1");
        var shift = await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput
        {
            BranchId = s.Branch, NormalShift = false, ExternalDoctorShift = true,
            ExternalDoctorCustomerId = s.Doctor.Id
        });
        var booking = await DoctorBookingAsync(actor, s.Branch, s.Doctor.Id, "S1",
            1, 350, 1);
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            var execution = await c.QuerySingleAsync<(Guid Id, Guid LineId)>(
                "SELECT be.id AS Id, el.id AS LineId FROM booking_executions be " +
                "JOIN booking_execution_lines el ON el.execution_id=be.id " +
                "WHERE be.booking_id=@id", new { id = booking.BookingId });
            // تعديل سعر التنفيذ إلى حصة المركز الصحيحة 122.50.
            await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
            {
                ShiftId = shift.Id, EntityType = "booking_execution",
                DocId = execution.Id, LineId = execution.LineId,
                Field = "unit_price", NewValue = "122.50"
            });
        }
        var preview = await _db.TreasuryService()
            .GetExternalDoctorSettlementAsync(actor, shift.Id);
        Assert.Equal(122.50m, preview.Revenues);
        Assert.Equal(122.50m, preview.Amount);

        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>(),
            new ShiftSettlementInput { Mode = ShiftSettlementModes.Doctor });

        Assert.Equal(122.50m, await AllocatedAsync(booking.BookingId));
        Assert.Equal(227.50m, await ClosedShareAsync(booking.BookingId));
        var reservations = await _db.Reservations().ListAsync(actor,
            new PageRequest { Page = 1, PageSize = 25 }, s.Doctor.Id, false, null,
            default, null, false);
        var row = Assert.Single(reservations.Items,
            r => r.BookingLineId == booking.LineId);
        Assert.Equal(122.50m, row.PaidAmount);
        Assert.Equal(0m, row.UncollectedValue);
        // قيمة الجلسة نفسها بحسب آخر تنفيذ فعّال، لا قيمة الحجز الأصلية.
        Assert.Equal(350m, row.UnitPrice);
        Assert.Equal(122.50m, row.EffectiveUnitPrice);
        Assert.Equal(122.50m, row.EffectiveBookingValue);
        Assert.Equal(122.50m, row.EffectiveExecutedValue);
        var paymentDetail = await _db.Reservations()
            .GetPaymentDetailAsync(actor, booking.LineId);
        Assert.Equal(122.50m, paymentDetail!.ServiceValue);
        Assert.Equal(0m, paymentDetail.DueAmount);
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, shift.Id);
        Assert.Equal(122.50m, report.RevenuesTotal);
        Assert.Equal(122.50m, report.CollectionsTotal);
        Assert.DoesNotContain(report.Lines,
            l => l.BookingId == booking.BookingId && l.IsUnpaid);
        Assert.Contains(report.Lines, l => l.BookingId == booking.BookingId &&
            l.PaymentStatus == ShiftPaymentStatuses.Paid && l.Revenue == 122.50m);
        var balance = await _db.TreasuryService().GetShiftCustomerBalanceAsync(
            actor, shift.Id, s.Doctor.Id);
        Assert.Equal(0m, balance!.TotalUnpaidAmount);

        // إعادة فتح وإغلاق لا تكرر التخصيص ولا إغلاق الحصة.
        await _db.TreasuryService().ReopenShiftAsync(actor, shift.Id, "اختبار حصة");
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>(),
            new ShiftSettlementInput { Mode = ShiftSettlementModes.Doctor });
        Assert.Equal(122.50m, await AllocatedAsync(booking.BookingId));
        Assert.Equal(227.50m, await ClosedShareAsync(booking.BookingId));
    }

    [Fact]
    public async Task Repair_closes_share_and_due_collections_excludes_reversals()
    {
        var actor = await _db.AdminActorAsync();
        var s = await SetupAsync("S2");
        var shift = await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput
        {
            BranchId = s.Branch, NormalShift = false, ExternalDoctorShift = true,
            ExternalDoctorCustomerId = s.Doctor.Id
        });
        var booking = await DoctorBookingAsync(actor, s.Branch, s.Doctor.Id, "S2",
            1, 350, 1);
        Guid adjustedId;
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            var execution = await c.QuerySingleAsync<(Guid Id, Guid LineId)>(
                "SELECT be.id AS Id, el.id AS LineId FROM booking_executions be " +
                "JOIN booking_execution_lines el ON el.execution_id=be.id " +
                "WHERE be.booking_id=@id", new { id = booking.BookingId });
            await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
            {
                ShiftId = shift.Id, EntityType = "booking_execution",
                DocId = execution.Id, LineId = execution.LineId,
                Field = "unit_price", NewValue = "122.50"
            });
            adjustedId = await c.ExecuteScalarAsync<Guid>(
                "SELECT id FROM booking_executions WHERE parent_execution_id=@id " +
                "AND execution_type='ADJUSTED'", new { id = execution.Id });
        }
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>(),
            new ShiftSettlementInput { Mode = ShiftSettlementModes.Doctor });
        await _db.TreasuryService().ReviewShiftAsync(actor, shift.Id);

        // محاكاة شفت قديم قبل 0324: لا تخصيص ولا إغلاق حصة، وتنفيذان
        // عكسيان مرحّلان كما ظهرا مكررين ‎-1‎ في تحصيلات مستحقة.
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync(
                "DELETE FROM booking_payments WHERE booking_id=@id",
                new { id = booking.BookingId });
            await c.ExecuteAsync(
                "DELETE FROM external_doctor_booking_closures WHERE booking_id=@id",
                new { id = booking.BookingId });
            await c.ExecuteAsync(
                "UPDATE shift_service_status SET is_paid=false, due_amount=227.50 " +
                "WHERE shift_id=@id", new { id = shift.Id });
            for (var i = 0; i < 2; i++)
            {
                var reversalId = Guid.CreateVersion7();
                await c.ExecuteAsync("""
                    INSERT INTO booking_executions
                        (id, branch_id, execution_date, booking_id, status,
                         execution_type, parent_execution_id, shift_id, notes)
                    SELECT @id, branch_id, execution_date, booking_id, 'posted',
                           'REVERSAL', id, shift_id, 'عكس تنفيذ خدمة'
                    FROM booking_executions WHERE id=@adjustedId
                    """, new { id = reversalId, adjustedId });
                await c.ExecuteAsync("""
                    INSERT INTO booking_execution_lines
                        (id, execution_id, booking_line_id, item_id, unit_id,
                         warehouse_id, quantity, unit_cost, cost_total,
                         metered_asset_id, meter_units, employee_id, unit_price,
                         net_amount, tax_amount, total_amount)
                    SELECT gen_random_uuid(), @reversalId, booking_line_id, item_id,
                           unit_id, warehouse_id, -1, unit_cost, -cost_total,
                           metered_asset_id, -meter_units, employee_id, 350,
                           -350, -tax_amount, -350
                    FROM booking_execution_lines WHERE execution_id=@adjustedId
                    """, new { reversalId, adjustedId });
            }
        }

        // قبل الإصلاح: صف واحد فعّال فقط، لا صفان سالبان، وجلسة واحدة.
        var dueBefore = await _db.SalesFinance().ListDueCollectionsAsync(actor,
            new DueCollectionsFilter { BranchId = s.Branch, CustomerId = s.Doctor.Id });
        var dueRow = Assert.Single(dueBefore.Rows,
            r => r.BookingId == booking.BookingId);
        Assert.Equal(1m, dueRow.ExecutedQty);
        Assert.Equal(350m, dueRow.ExecutedValue);
        Assert.Equal(1, dueRow.SessionsSincePurchase);
        var dueAggregated = await _db.SalesFinance().ListDueCollectionsAsync(actor,
            new DueCollectionsFilter
            {
                BranchId = s.Branch, CustomerId = s.Doctor.Id,
                ViewMode = DueCollectionViewMode.Aggregated
            });
        var aggregatedRow = Assert.Single(dueAggregated.Rows,
            r => r.BookingId == booking.BookingId);
        Assert.Equal(1m, aggregatedRow.ExecutedQty);
        Assert.Equal(350m, aggregatedRow.ExecutedValue);

        var preview = await _db.TreasuryService()
            .PreviewExternalDoctorSettlementRepairAsync(actor, s.Branch);
        var row = Assert.Single(preview, r => r.ShiftId == shift.Id);
        Assert.True(row.IsEligible);
        Assert.Equal(122.50m, row.Revenues);
        Assert.Equal(122.50m, row.AllocatableAmount);
        Assert.Equal(227.50m, row.ClosureAmount);
        var detail = Assert.Single(row.Details);
        Assert.Equal(350m, detail.GrossExecutedValue);
        Assert.Equal(122.50m, detail.EffectiveNetAmount);
        Assert.Equal(350m, detail.DueBefore);
        Assert.Equal(227.50m, detail.ClosureAmount);
        Assert.Equal(0m, detail.DueAfter);

        var result = await _db.TreasuryService()
            .ApplyExternalDoctorSettlementRepairAsync(actor, s.Branch,
                new[] { shift.Id });
        Assert.Equal(1, result.ShiftsApplied);
        Assert.Equal(122.50m, result.AllocatedAmount);
        Assert.Equal(227.50m, result.ClosedAmount);
        Assert.Equal(122.50m, await AllocatedAsync(booking.BookingId));
        Assert.Equal(227.50m, await ClosedShareAsync(booking.BookingId));

        var dueAfter = await _db.SalesFinance().ListDueCollectionsAsync(actor,
            new DueCollectionsFilter { BranchId = s.Branch, CustomerId = s.Doctor.Id });
        Assert.DoesNotContain(dueAfter.Rows, r => r.BookingId == booking.BookingId);
        var reservations = await _db.Reservations().ListAsync(actor,
            new PageRequest { Page = 1, PageSize = 25 }, s.Doctor.Id, false, null,
            default, null, false);
        Assert.Equal(0m, Assert.Single(reservations.Items,
            r => r.BookingLineId == booking.LineId).UncollectedValue);
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, shift.Id);
        Assert.DoesNotContain(report.Lines, l => l.IsUnpaid);
        Assert.Contains(report.Lines, l => l.BookingId == booking.BookingId &&
            l.PaymentStatus == ShiftPaymentStatuses.Paid && l.Revenue == 122.50m);
        // سطرا العكس أثر تاريخي بلا وصف مسدد/غير مسدد.
        Assert.All(report.Lines.Where(l => l.Quantity == -1m),
            l => Assert.Null(l.PaymentStatus));

        var again = await _db.TreasuryService()
            .ApplyExternalDoctorSettlementRepairAsync(actor, s.Branch,
                new[] { shift.Id });
        Assert.Equal(0, again.ShiftsApplied);
        Assert.Equal(122.50m, await AllocatedAsync(booking.BookingId));
        Assert.Equal(227.50m, await ClosedShareAsync(booking.BookingId));
    }

}
