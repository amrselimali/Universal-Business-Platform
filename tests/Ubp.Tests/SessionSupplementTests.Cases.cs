using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

public sealed partial class SessionSupplementTests
{
    [Fact]
    public async Task Selfie_paid_supplement_single_shift_row_and_posts_with_review()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("SELF", selfie: true);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        var originalLineId = await ExecuteOneAsync(f, pulses: 100);

        var result = await _db.BookingService().CreateSessionSupplementAsync(actor,
            Input(f, originalLineId));

        // مسودة على شفت الأصل، وإيصال سداد مسودة، والمستحق رجع صفرًا.
        Assert.Equal(ExecutionStatuses.Draft, result.ExecutionStatus);
        Assert.Equal(shift.Id, result.ShiftId);
        Assert.Equal(VoucherStatuses.Draft, result.VoucherStatus);
        var balance = await BalanceAsync(f);
        Assert.Equal(0, balance.Due);
        Assert.Equal(0, balance.Uncollected);
        Assert.Equal(500, balance.Total);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var line = await connection.QuerySingleAsync<(
            decimal Qty, decimal Pulses, Guid? EmployeeId, Guid? AssetId,
            decimal Net, decimal Total, DateOnly Date)>("""
            SELECT el.quantity, el.meter_units, el.employee_id, el.metered_asset_id,
                   el.net_amount, el.total_amount, be.execution_date
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            WHERE be.id = @id
            """, new { id = result.ExecutionId });
        Assert.Equal(0, line.Qty);
        Assert.Equal(50, line.Pulses);
        Assert.Equal(f.EmployeeId, line.EmployeeId);
        Assert.Equal(f.AssetId, line.AssetId);
        Assert.Equal(50, line.Net);
        Assert.Equal(50, line.Total);
        Assert.Equal(DateOnly.FromDateTime(DateTime.Today), line.Date);
        // قيمة الحجز الفعّالة لا تُعاد كتابتها 550 والمتبقي صفر.
        var view = await connection.QuerySingleAsync<(decimal Value, decimal Remaining)>("""
            SELECT effective_booking_value, remaining_qty FROM v_customer_reservations
            WHERE booking_line_id = @id
            """, new { id = f.LineId });
        Assert.Equal(500, view.Value);
        Assert.Equal(0, view.Remaining);

        // المحفظة لا تزيد: لا رصيد للعميلة ولا غير مسدد.
        var wallet = await _db.Reservations()
            .GetCustomerServiceBalanceAsync(actor, f.Branch, f.Customer.Id);
        Assert.All(wallet.Rows, r =>
        {
            Assert.Equal(0, r.DueToCustomer);
            Assert.Equal(0, r.DueFromCustomer);
        });

        // سطر ملحق واحد: إيراد 50 وبلصات 50 ومحصل 50، والأصل 500/100 وحده.
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, shift.Id);
        var supplementRow = Assert.Single(report.Lines, l => l.Source == "ملحق جلسة");
        Assert.Equal(50, supplementRow.Revenue);
        Assert.Equal(50, supplementRow.MeterUnits);
        Assert.Equal(50, supplementRow.Collected);
        Assert.Equal(0, supplementRow.DueAmount);
        var originalRow = Assert.Single(report.Lines,
            l => l.Source.Contains("تنفيذ خدمة محجوزة"));
        Assert.Equal(500, originalRow.Revenue);
        Assert.Equal(100, originalRow.MeterUnits);
        Assert.Equal(150, report.MeterUnitsTotal);
        Assert.Empty(report.UnpaidServices);
        // متوقع الخزينة زاد بإيصال الملحق فورًا: سداد الأصل قبل الشفت،
        // فحركة الشفت ومتوقعه هما 50 الملحق وحدهما.
        var count = Assert.Single(report.CashCounts, c => c.TreasuryId == f.TreasuryId);
        Assert.Equal(50, count.Movement);
        Assert.Equal(50, count.ExpectedCash);

        // اعتماد المراجعة يرحّل الأصل والملحق والإيصال والعدّاد مرة واحدة.
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id);
        await _db.TreasuryService().ReviewShiftAsync(actor, shift.Id);
        Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM booking_executions WHERE id = @id",
            new { id = result.ExecutionId }));
        Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM vouchers WHERE id = @id", new { id = result.VoucherId }));
        Assert.Equal(150, await connection.ExecuteScalarAsync<decimal>(
            "SELECT current_meter_value FROM fixed_assets WHERE id = @id",
            new { id = f.AssetId }));
        Assert.Equal(50, await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.credit), 0) FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.source_type = 'execution' AND e.status = 'posted'
              AND l.credit = 50
            """));
    }

    [Fact]
    public async Task Multi_session_partial_keeps_remaining_and_lists_executed_only()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("MULTI", quantity: 3, unitPrice: 100, pay: 300);
        await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        var originalLineId = await ExecuteOneAsync(f, pulses: 100);

        var sessions = await _db.BookingService()
            .ListSupplementSessionsAsync(actor, f.Branch, f.LineId);
        Assert.Single(sessions);

        await _db.BookingService().CreateSessionSupplementAsync(actor,
            Input(f, originalLineId));

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var line = await connection.QuerySingleAsync<(
            decimal Delivered, decimal Reserved, decimal UnitPrice, decimal Total)>("""
            SELECT l.delivered_qty, l.reserved_qty, l.unit_price, b.total_amount
            FROM booking_lines l JOIN bookings b ON b.id = l.booking_id
            WHERE l.id = @id
            """, new { id = f.LineId });
        Assert.Equal(1, line.Delivered);
        Assert.Equal(2, line.Reserved);
        Assert.Equal(100, line.UnitPrice);
        Assert.Equal(300, line.Total);
        Assert.Equal(0, (await BalanceAsync(f)).Due);
    }

    [Fact]
    public async Task Frozen_original_supplement_drafts_on_current_shift()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("FRZ");
        // بلا شفت: الأصل مرحّل فورًا (مجمد).
        var originalLineId = await ExecuteOneAsync(f);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });

        var result = await _db.BookingService().CreateSessionSupplementAsync(actor,
            Input(f, originalLineId));
        Assert.Equal(ExecutionStatuses.Draft, result.ExecutionStatus);
        Assert.Equal(shift.Id, result.ShiftId);

        var report = await _db.TreasuryService().GetShiftReportAsync(actor, shift.Id);
        var row = Assert.Single(report.Lines, l => l.Source == "ملحق جلسة");
        Assert.Equal(50, row.Revenue);
        Assert.Equal(50, row.Collected);
        Assert.DoesNotContain(report.Lines, l => l.Revenue == 500);

        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id);
        await _db.TreasuryService().ReviewShiftAsync(actor, shift.Id);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM booking_executions WHERE id = @id",
            new { id = result.ExecutionId }));
    }

    [Fact]
    public async Task Unpaid_supplement_due_is_visible_and_collectable()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("UNPAID");
        await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        var originalLineId = await ExecuteOneAsync(f);

        var result = await _db.BookingService().CreateSessionSupplementAsync(actor,
            Input(f, originalLineId, pay: false));
        Assert.Null(result.VoucherId);
        var balance = await BalanceAsync(f);
        Assert.Equal(50, balance.Due);
        Assert.Equal(50, balance.Uncollected);

        var outstanding = await _db.BookingCollections()
            .ListOutstandingAsync(actor, f.Branch, f.Customer.Id);
        Assert.Equal(50, Assert.Single(outstanding).RemainingAmount);

        // التحصيل العادي يقفل استحقاق الملحق.
        await _db.BookingCollections().CollectAsync(actor, new BookingCollectionInput
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id, TreasuryId = f.TreasuryId,
            DocDate = DateTime.Today,
            Lines = { new BookingCollectionLineInput { BookingId = f.Booking.Id, Amount = 50 } },
            Payments =
            {
                new PosPaymentInput
                { TreasuryId = f.TreasuryId, TreasuryMethodId = f.MethodId, Amount = 50 }
            }
        });
        Assert.Equal(0, (await BalanceAsync(f)).Due);
    }

    [Fact]
    public async Task Doctor_supplement_net_ratio_and_commission_candidate_after_posting()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("DOC");
        // حصة مركز 35%: صافي سطر الحجز 175 من 500 قبل التنفيذ.
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET net_amount = 175 WHERE id = @id",
                new { id = f.LineId });
        }
        var originalLineId = await ExecuteOneAsync(f);
        var result = await _db.BookingService().CreateSessionSupplementAsync(actor,
            Input(f, originalLineId));
        // بلا شفت يُرحَّل فورًا: إيراد الملحق 17.50 وحصة الدكتور 32.50 من مبلغه.
        Assert.Equal(ExecutionStatuses.Posted, result.ExecutionStatus);

        await using var check = new NpgsqlConnection(TestDb.AdminConnection);
        await check.OpenAsync();
        var line = await check.QuerySingleAsync<(decimal Net, decimal Total, Guid? EmployeeId)>("""
            SELECT el.net_amount, el.total_amount, el.employee_id
            FROM booking_execution_lines el WHERE el.execution_id = @id
            """, new { id = result.ExecutionId });
        Assert.Equal(17.50m, line.Net);
        Assert.Equal(50, line.Total);
        Assert.Equal(f.EmployeeId, line.EmployeeId);
        Assert.Equal(0, (await BalanceAsync(f)).Due);

        // عمولة الدكتور: سطر الملحق مرشح بتاريخ الجلسة الأصلية وإيراده الصافي.
        var candidates = await new PayrollCommissionRepository(_db.Factory)
            .ListCandidatesAsync(f.EmployeeId, f.Branch,
                DateOnly.FromDateTime(DateTime.Today.AddDays(-1)),
                DateOnly.FromDateTime(DateTime.Today.AddDays(1)),
                Guid.CreateVersion7(), PayrollCommissionRevenueBases.Net);
        var supplement = Assert.Single(candidates,
            c => c.Revenue == 17.50m && c.MeterUnits == 50);
        Assert.Equal(DateOnly.FromDateTime(DateTime.Today), supplement.ExecutionDate);
    }
}
