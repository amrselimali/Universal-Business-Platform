using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

public sealed partial class BookingChargeTests
{
    [Fact]
    public async Task Employee_partial_charge_reduces_due_immediately_without_gl_or_penalty()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("P1");
        Assert.Equal(500, await RemainingAsync(f));

        var charge = await ChargeAsync(f, 100);

        Assert.Equal(BookingChargeStatuses.Draft, charge.Status);
        Assert.StartsWith("BCH", charge.DocNo);
        Assert.Equal(f.Chart["1150"].Id, charge.DebitAccountId);
        Assert.Equal(f.Chart["1110"].Id, charge.CreditAccountId);
        // المستحق نقص فورًا قبل الترحيل، ولا أثر في الأستاذ ولا صف خصم بعد.
        Assert.Equal(400, await RemainingAsync(f));
        Assert.Equal(0, await GlBalanceAsync(f.Chart["1150"].Id, f.Branch));
        Assert.Equal(0, await GlBalanceAsync(f.Chart["1110"].Id, f.Branch));
        Assert.Equal(0, await PenaltyCountAsync(f));

        var entry = await _db.JournalEntryRepo.GetAsync(charge.JournalEntryId!.Value);
        Assert.Equal(EntryStatuses.Draft, entry!.Status);
        Assert.Equal(EntrySources.BookingCharge, entry.SourceType);
        var lines = await ScalarAsync<int>("""
            SELECT count(*)::int FROM journal_entry_lines
            WHERE entry_id = @id AND ((debit = 100 AND employee_id = @employeeId)
                   OR (credit = 100 AND customer_id = @customerId))
            """, new { id = charge.JournalEntryId, employeeId = f.EmployeeId,
                customerId = f.CustomerId });
        Assert.Equal(2, lines);

        // محرك المرتبات لا يرى شيئًا قبل اعتماد الشفت.
        var due = await new PayrollOperationsRepository(_db.Factory).ListDuePenaltiesAsync(
            f.EmployeeId, DateOnly.FromDateTime(DateTime.Today.AddDays(-30)),
            DateOnly.FromDateTime(DateTime.Today.AddDays(30)));
        Assert.Empty(due);

        // تقرير الشفت: سطر تحصيل عادي داخل جدول الإيرادات والتحصيل بسلوك سطر
        // تحصيل جلسة الموظف — يدخل إجمالي المحصل، بلا إيراد وبلا أثر على عدّ النقدية.
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var row = Assert.Single(report.Lines,
            l => l.Source is not null && l.Source.StartsWith("تحميل على موظف"));
        Assert.Equal(100, row.Collected);
        Assert.Equal(0, row.Revenue);
        Assert.Null(row.TreasuryName);
        Assert.Contains("موظف تحميل P1", row.Source);
        Assert.Contains("جلسات موظفين", row.Source);
        Assert.Equal(100, report.CollectionsTotal);
        Assert.All(report.CashCounts, c => Assert.Equal(c.OpeningCash, c.ExpectedCash));
    }

    [Fact]
    public async Task Cap_is_the_remaining_due_only_execution_is_not_a_criterion()
    {
        // عربون 100: متبقي 400 هو السقف وحده، رغم أن المنفذ − المسدد = 200.
        var f = await SetupAsync("CAP1", deposit: 100);
        var info = await _db.BookingCharges().GetChargeableAsync(
            await _db.AdminActorAsync(), f.Branch, f.BookingId);
        Assert.Equal(300, info.ExecutedValue);
        Assert.Equal(100, info.PaidAmount);
        Assert.Equal(400, info.RemainingDue);
        Assert.Equal(400, info.CapAmount);

        var ex = await Assert.ThrowsAsync<ValidationAppException>(() => ChargeAsync(f, 401));
        Assert.Equal("validation.booking_charge_exceeds_due", ex.Code);

        // تحميل جزئي بأي مبلغ حتى المتبقي، ثم الباقي جزئيًا أيضًا.
        await ChargeAsync(f, 200);
        Assert.Equal(200, await RemainingAsync(f));
        await Assert.ThrowsAsync<ValidationAppException>(() => ChargeAsync(f, 201));
        await ChargeAsync(f, 200);
        Assert.Equal(0, await RemainingAsync(f));

        // مسوّى 450 ⇒ متبقي 50 هو السقف.
        var f2 = await SetupAsync("CAP2");
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE bookings SET settled_amount = 450 WHERE id = @id",
                new { id = f2.BookingId });
        await Assert.ThrowsAsync<ValidationAppException>(() => ChargeAsync(f2, 51));
        await ChargeAsync(f2, 50);
    }

    [Fact]
    public async Task No_open_shift_and_no_permission_are_rejected_single_screen_grant_works()
    {
        var noShift = await SetupAsync("NS1", openShift: false);
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() => ChargeAsync(noShift, 50));
        Assert.Equal("pos.open_shift_first", ex.Code);

        var f = await SetupAsync("PM1");
        var nobody = new ActorContext
        {
            UserId = Guid.NewGuid(), Username = "bch-none", IsAdmin = false,
            CurrentBranchId = f.Branch, AllowedBranchIds = new[] { f.Branch },
            AllBranchIds = new[] { f.Branch }
        };
        await Assert.ThrowsAsync<ForbiddenException>(() => ChargeAsync(f, 50, actor: nobody));

        // منح تحميل الموظف على شاشة نقطة البيع يكفي للموظف لا للحساب، ومنحه على الخدمات المحجوزة لا يكفي.
        var employeeOnly = await GrantedActorAsync(f, "PM1E", ScreenCodes.PosTerminal,
            ActionCodes.ChargeToEmployee);
        var charge = await ChargeAsync(f, 50, actor: employeeOnly);
        Assert.Equal(BookingChargeKinds.Employee, charge.ChargeKind);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            ChargeAsync(f, 50, BookingChargeKinds.Account, actor: employeeOnly));

        // ومنح تحميل الحساب على نفس الشاشة يكفي للحساب.
        var accountOnly = await GrantedActorAsync(f, "PM1A", ScreenCodes.PosTerminal,
            ActionCodes.ChargeToAccount);
        var accountCharge = await ChargeAsync(f, 50, BookingChargeKinds.Account,
            actor: accountOnly);
        Assert.Equal(BookingChargeKinds.Account, accountCharge.ChargeKind);
    }

    [Fact]
    public async Task Draft_edit_and_cancel_are_reflected_on_due_payment_and_entry()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("ED1");
        var charge = await ChargeAsync(f, 100);

        // تعديل المبلغ والنوع (جلسات ← جزائي): المستحق وسطر السداد والقيد ينعكسون.
        var edited = await _db.BookingCharges().UpdateAsync(actor, charge.Id,
            new BookingChargeInput
            {
                BranchId = f.Branch, BookingId = f.BookingId,
                ChargeKind = BookingChargeKinds.Employee, EmployeeId = f.EmployeeId,
                EmployeeChargeType = EmployeeChargeTypes.Penalty, Amount = 150,
                DocDate = DateTime.Today
            });
        Assert.Equal(150, edited.Amount);
        Assert.Equal(f.Chart["1140"].Id, edited.DebitAccountId);
        Assert.Equal(350, await RemainingAsync(f));
        Assert.Equal(150, await ScalarAsync<decimal>(
            "SELECT amount FROM booking_payments WHERE booking_charge_id = @id",
            new { id = charge.Id }));
        Assert.Equal(150, await ScalarAsync<decimal>(
            "SELECT total_debit FROM journal_entries WHERE id = @id",
            new { id = charge.JournalEntryId }));

        // التبديل لتحميل حساب ثم الإلغاء: المستحق يعود كاملًا والمستند ملغي برقمه.
        var switched = await _db.BookingCharges().UpdateAsync(actor, charge.Id,
            new BookingChargeInput
            {
                BranchId = f.Branch, BookingId = f.BookingId,
                ChargeKind = BookingChargeKinds.Account, DebitAccountId = f.Chart["1130"].Id,
                Amount = 120, DocDate = DateTime.Today
            });
        Assert.Equal(BookingChargeKinds.Account, switched.ChargeKind);
        Assert.Null(switched.EmployeeId);
        Assert.Equal(380, await RemainingAsync(f));

        var cancelled = await _db.BookingCharges().CancelAsync(actor, charge.Id);
        Assert.Equal(BookingChargeStatuses.Cancelled, cancelled.Status);
        Assert.Equal(charge.DocNo, cancelled.DocNo);
        Assert.Null(cancelled.JournalEntryId);
        Assert.Equal(500, await RemainingAsync(f));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT count(*)::int FROM booking_payments WHERE booking_charge_id = @id",
            new { id = charge.Id }));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT count(*)::int FROM journal_entries WHERE id = @id",
            new { id = charge.JournalEntryId }));
    }

    [Fact]
    public async Task Charge_entry_cannot_be_posted_or_deleted_manually()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("JG1");
        var charge = await ChargeAsync(f, 80);

        var post = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.JournalEntryService().PostAsync(actor, charge.JournalEntryId!.Value));
        Assert.Equal("validation.booking_charge_not_draft", post.Code);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.JournalEntryService().DeleteAsync(actor, charge.JournalEntryId!.Value));
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.JournalEntryService().CancelAsync(actor, charge.JournalEntryId!.Value));

        // القيد ما زال مسودة والمستحق منقوصًا بالتحميل.
        var entry = await _db.JournalEntryRepo.GetAsync(charge.JournalEntryId!.Value);
        Assert.Equal(EntryStatuses.Draft, entry!.Status);
        Assert.Equal(420, await RemainingAsync(f));
    }
}
