using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

public sealed partial class BookingChargeTests
{
    [Fact]
    public async Task Approval_posts_entry_and_creates_exactly_one_payroll_deduction()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("AP1");
        var charge = await ChargeAsync(f, 120);

        await _db.TreasuryRepo.CloseShiftAsync(f.ShiftId, null, null, actor.UserId, false);
        // التحميل المسودة ضمن بنود مراجعة الشفت.
        Assert.Equal(1, await ScalarAsync<int>("""
            SELECT count(*)::int FROM shift_review_items
            WHERE shift_id = @shiftId AND entity_type = 'booking_charge' AND entity_id = @id
            """, new { shiftId = f.ShiftId, id = charge.Id }));

        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);

        var posted = await _db.BookingCharges().GetAsync(actor, charge.Id);
        Assert.Equal(BookingChargeStatuses.Posted, posted.Status);
        Assert.NotNull(posted.PenaltyId);
        var entry = await _db.JournalEntryRepo.GetAsync(charge.JournalEntryId!.Value);
        Assert.Equal(EntryStatuses.Posted, entry!.Status);
        Assert.Equal(120, await GlBalanceAsync(f.Chart["1150"].Id, f.Branch));
        Assert.Equal(-120, await GlBalanceAsync(f.Chart["1110"].Id, f.Branch));

        Assert.Equal(1, await PenaltyCountAsync(f));
        (string Kind, decimal Amount, string? DocNo) penalty;
        await using (var connection = await _db.Factory.OpenAsync())
            penalty = await connection.QuerySingleAsync<(string, decimal, string?)>("""
                SELECT kind, amount, doc_no FROM employee_penalties
                WHERE employee_id = @employeeId AND source_type = 'booking_charge'
                """, new { employeeId = f.EmployeeId });
        Assert.Equal("booking_charge", penalty.Kind);
        Assert.Equal(120, penalty.Amount);
        Assert.Equal(charge.DocNo, penalty.DocNo);

        // محرك المرتبات يرى الخصم الآن مرة واحدة.
        var due = await new PayrollOperationsRepository(_db.Factory).ListDuePenaltiesAsync(
            f.EmployeeId, DateOnly.FromDateTime(DateTime.Today.AddDays(-30)),
            DateOnly.FromDateTime(DateTime.Today.AddDays(30)));
        Assert.Equal(120, due.Sum(d => d.DueAmount));

        // بعد الاعتماد: لا تعديل ولا إلغاء.
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingCharges().UpdateAsync(actor, charge.Id, new BookingChargeInput
            {
                BranchId = f.Branch, BookingId = f.BookingId,
                ChargeKind = BookingChargeKinds.Employee, EmployeeId = f.EmployeeId,
                Amount = 100, DocDate = DateTime.Today
            }));
        Assert.Equal("validation.booking_charge_not_draft", ex.Code);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingCharges().CancelAsync(actor, charge.Id));

        // إعادة الاعتماد مقفلة بعد الاعتماد (قفل الشفت)، ثم إعادة الفتح
        // والإغلاق والاعتماد: لا خصم ثانٍ في الحالتين.
        var locked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId));
        Assert.Equal("validation.shift_review_locked", locked.Code);
        Assert.Equal(1, await PenaltyCountAsync(f));
        await _db.TreasuryRepo.ReopenShiftAsync(f.ShiftId, "إعادة فحص", actor.UserId);
        await CloseAndReviewAsync(f);
        Assert.Equal(1, await PenaltyCountAsync(f));
    }

    [Fact]
    public async Task Account_charge_partial_and_full_posts_without_penalty()
    {
        var f = await SetupAsync("AC1");
        var partial = await ChargeAsync(f, 100, BookingChargeKinds.Account);
        Assert.Equal(400, await RemainingAsync(f));
        var full = await ChargeAsync(f, 200, BookingChargeKinds.Account);
        Assert.Equal(200, await RemainingAsync(f));
        Assert.Equal(f.Chart["1130"].Id, partial.DebitAccountId);
        Assert.Null(partial.EmployeeId);

        await CloseAndReviewAsync(f);

        Assert.Equal(0, await PenaltyCountAsync(f));
        Assert.Equal(300, await GlBalanceAsync(f.Chart["1130"].Id, f.Branch));
        Assert.Equal(-300, await GlBalanceAsync(f.Chart["1110"].Id, f.Branch));
        var actor = await _db.AdminActorAsync();
        Assert.Equal(BookingChargeStatuses.Posted,
            (await _db.BookingCharges().GetAsync(actor, full.Id)).Status);

        // بعد الترحيل: سطرا تحميل على حساب داخل جدول التحصيلات يدخلان إجمالي
        // المحصل (100 + 200)، بلا إيراد وبلا أثر على النقد المتوقع أو العدّ.
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var rows = report.Lines
            .Where(l => l.Source is not null && l.Source.StartsWith("تحميل على حساب"))
            .ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(300, rows.Sum(l => l.Collected));
        Assert.All(rows, l => Assert.Equal(0, l.Revenue));
        Assert.All(rows, l => Assert.Null(l.TreasuryName));
        Assert.Equal(300, report.CollectionsTotal);
        Assert.All(report.CashCounts, c => Assert.Equal(c.OpeningCash, c.ExpectedCash));
    }

    [Fact]
    public async Task Three_employee_types_use_their_accounts_and_treatment_falls_back()
    {
        var f = await SetupAsync("TY1");
        var sessions = await ChargeAsync(f, 50, type: EmployeeChargeTypes.EmployeeSessions);
        var treatment = await ChargeAsync(f, 50, type: EmployeeChargeTypes.Treatment);
        var penalty = await ChargeAsync(f, 50, type: EmployeeChargeTypes.Penalty);
        Assert.Equal(f.Chart["1150"].Id, sessions.DebitAccountId);
        Assert.Equal(f.Chart["1120"].Id, treatment.DebitAccountId);
        Assert.Equal(f.Chart["1140"].Id, penalty.DebitAccountId);

        // علاجي بلا ضبط حسابه: يرجع لحساب جزاءات الموظفين.
        var fallback = await SetupAsync("TY2", treatmentAccount: false);
        var charge = await ChargeAsync(fallback, 50, type: EmployeeChargeTypes.Treatment);
        Assert.Equal(fallback.Chart["1140"].Id, charge.DebitAccountId);
    }

    [Fact]
    public async Task Advance_settlement_after_approval_reduces_engine_deduction()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("ST1");
        var charge = await ChargeAsync(f, 200);
        var advances = new EmployeeAdvanceRepository(_db.Factory);
        var lineId = await ScalarAsync<Guid>("""
            SELECT id FROM journal_entry_lines WHERE entry_id = @id AND debit > 0
            """, new { id = charge.JournalEntryId });

        // تسوية سطر تحميل قيده غير مرحّل مرفوضة.
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() => advances.SettleAsync(
            new EmployeeAdvanceSettlementInput
            {
                SourceLineId = lineId, Amount = 10,
                Method = EmployeeAdvanceSettlementMethods.Account,
                OffsetAccountId = f.Chart["1130"].Id, SettleDate = DateTime.Today
            }, actor.UserId));
        Assert.Equal("validation.booking_charge_not_posted", ex.Code);

        await CloseAndReviewAsync(f);

        // السطر يظهر في شاشة السلف بنوع جزاء وباسم الموظف.
        var linked = await advances.ListLinkedPostingsAsync(new EmployeeAdvanceFilter
        {
            BranchId = f.Branch, EmployeeId = f.EmployeeId
        });
        var row = Assert.Single(linked, r => r.LineId == lineId);
        Assert.Equal("penalty", row.Kind);
        Assert.Equal(0, row.SettledAmount);

        await advances.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            SourceLineId = lineId, Amount = 80,
            Method = EmployeeAdvanceSettlementMethods.Account,
            OffsetAccountId = f.Chart["1130"].Id, SettleDate = DateTime.Today
        }, actor.UserId);

        linked = await advances.ListLinkedPostingsAsync(new EmployeeAdvanceFilter
        {
            BranchId = f.Branch, EmployeeId = f.EmployeeId
        });
        Assert.Equal(80, Assert.Single(linked, r => r.LineId == lineId).SettledAmount);

        // المحرك يخصم المتبقي فقط (200 − 80) فلا خصم مزدوج للمسوّى.
        var due = await new PayrollOperationsRepository(_db.Factory).ListDuePenaltiesAsync(
            f.EmployeeId, DateOnly.FromDateTime(DateTime.Today.AddDays(-30)),
            DateOnly.FromDateTime(DateTime.Today.AddDays(30)));
        Assert.Equal(120, due.Sum(d => d.DueAmount));
    }

    [Fact]
    public async Task Customer_settlement_refund_excludes_the_non_cash_charge()
    {
        var actor = await _db.AdminActorAsync();
        // عربون نقدي 200 + تحميل موظف 100 (السقف: منفذ 300 − مسدد 200).
        var f = await SetupAsync("RF1", deposit: 200);
        await ChargeAsync(f, 100);
        Assert.Equal(200, await RemainingAsync(f));

        // تفاصيل سداد الخدمة تجمع العربون والتحميل وتطابق المسدد.
        var detail = await new ReservationRepository(_db.Factory)
            .GetPaymentDetailAsync(f.BookingLineId);
        Assert.NotNull(detail);
        Assert.Equal(300, detail!.PaidAmount);
        Assert.Contains(detail.Rows, r => r.Kind == "تحميل على موظف" && r.Amount == 100);
        Assert.Equal(detail.PaidAmount, detail.Rows.Sum(r => r.Amount));

        // الاسترداد على النقدي فقط: 200 − (3 منفذ × 50) = 50 لا 150.
        var result = await _db.BookingSettlements().SettleAsync(actor,
            new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.CustomerId, TreasuryId = f.TreasuryId,
                DocDate = DateTime.Today,
                Lines =
                {
                    new BookingSettlementLineInput
                    {
                        BookingId = f.BookingId, BookingLineId = f.BookingLineId,
                        ExternalUnitPrice = 50
                    }
                }
            });
        Assert.Equal(50, result.TotalRefund);
    }
}
