using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// علامات Audit في تقرير الشفت — 0317: صلاحية منفصلة، حفظ فوري وإلغاء في
/// أي شفت مغلق لم تُعتمد مراجعته (حتى بقيمة قديمة none)، هوية صف ثابتة في
/// الأجزاء الأربعة، وقفل بعد الاعتماد مع رفض السيرفر، ولا علامات في المفتوح.
/// </summary>
public sealed class ShiftAuditMarkTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ShiftAuditMarkTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid TreasuryId, Guid ShiftId,
        string LineKey, string ExpenseKey, string CashKey, Guid AssetId, string MeterKey,
        Guid AppointmentId);

    /// <summary>
    /// شفت فيه صف تحصيل عميل وصف مصروف (تسوية وسيط) وعداد جهاز وصف عدّ خزينة،
    /// ثم يُغلق فيصبح مغلقاً تحت المراجعة.
    /// </summary>
    private async Task<Fixture> ClosedShiftAsync(string suffix, bool close = true)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await TreasuryFixtures.MapDefaultsAsync(_db, actor, chart);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.CashClearing,
            chart["1130"].Id);
        var branch = await _db.CreateBranchAsync("AUD-B-" + suffix, "فرع Audit " + suffix);
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "AUD-T-" + suffix, NameAr = "خزينة Audit " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "AUD-C-" + suffix, NameAr = "عميل Audit " + suffix });

        var assetId = Guid.CreateVersion7();
        await using (var connection = await _db.Factory.OpenAsync())
        {
            var categoryId = await connection.ExecuteScalarAsync<Guid>("""
                INSERT INTO asset_categories (code, name_ar, depreciation_method,
                    useful_life_months, is_metered)
                VALUES (@code, @code, 'LINEAR', 60, true) RETURNING id
                """, new { code = "AUD-CAT-" + suffix });
            await connection.ExecuteAsync("""
                INSERT INTO fixed_assets (id, code, name_ar, category_id, branch_id,
                    purchase_date, cost, is_metered, meter_type, current_meter_value)
                VALUES (@assetId, @code, @name, @categoryId, @branch,
                    current_date, 0, true, 'PAGES', 0)
                """, new
            {
                assetId, code = "AUD-M-" + suffix, name = "عداد Audit " + suffix,
                categoryId, branch
            });
        }

        // موعد موظف في اليوم التالي لجدول «مواعيد الموظفين» — 0357.
        var appointmentId = Guid.CreateVersion7();
        await using (var connection = await _db.Factory.OpenAsync())
        {
            var employeeId = Guid.CreateVersion7();
            await connection.ExecuteAsync(
                "INSERT INTO employees (id, code, name_ar) VALUES (@id, @code, @name)",
                new { id = employeeId, code = "AUD-E-" + suffix, name = "موظف Audit " + suffix });
            var startsAt = new DateTimeOffset(
                DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(12), TimeSpan.Zero);
            await connection.ExecuteAsync("""
                INSERT INTO appointments (id, branch_id, employee_id, starts_at, ends_at)
                VALUES (@appointmentId, @branch, @employeeId, @startsAt, @endsAt)
                """, new
            {
                appointmentId, branch, employeeId, startsAt,
                endsAt = startsAt.AddHours(1)
            });
        }

        var treasury = _db.TreasuryService();
        var shift = await treasury.OpenShiftAsync(actor, new ShiftInput
        { NormalShift = true, BranchId = branch });
        var methodId = (await _db.TreasuryRepo.ListMethodsAsync(treasuryId)).First().Id;
        await treasury.CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Receipt, BranchId = branch, DocDate = DateTime.Today,
            PartyType = "C", PartyId = customer.Id, PartyName = customer.NameAr,
            TreasuryId = treasuryId,
            Lines = { new VoucherLineInput { TreasuryMethodId = methodId, Amount = 100 } }
        });
        await treasury.SettleClearingAsync(actor, treasuryId, chart["1130"].Id, 40,
            DateTime.Today, "AUD-" + suffix, branch, shift.Id);

        if (close)
            await treasury.CloseShiftAsync(actor, shift.Id, new List<ShiftCashCountInput>
            { new() { TreasuryId = treasuryId, CountedCash = 140 } });

        // مفاتيح Audit لا تُرسل في تقرير الشفت المفتوح أصلاً؛ تُقرأ بعد الإغلاق.
        var report = await treasury.GetShiftReportAsync(actor, shift.Id);
        var lineKey = close
            ? Assert.Single(report.Lines, l => l.CustomerId == customer.Id).AuditKey!
            : "receipt:open";
        var expenseKey = close
            ? Assert.Single(report.Expenses,
                e => e.Description!.Contains("تسوية حساب وسيط")).AuditKey!
            : "clearing_settlement:open";
        if (close)
        {
            Assert.StartsWith("receipt:", lineKey);
            Assert.StartsWith("clearing_settlement:", expenseKey);
        }
        return new Fixture(branch, treasuryId, shift.Id, lineKey, expenseKey,
            "treasury:" + treasuryId, assetId, "meter:" + assetId, appointmentId);
    }

    private async Task<ActorContext> UserWithAsync(string suffix, Guid branch,
        params string[] actions)
    {
        var userId = await _db.CreateUserAsync("aud-user-" + suffix, "Test-User!2026",
            new[] { branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "AUD-R-" + suffix });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var action in actions)
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions (role_id, screen_code, action_code,
                    is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 1)
                """, new { roleId, screen = ScreenCodes.TreasuryShifts, action });
        return new ActorContext
        {
            UserId = userId, Username = "aud-user-" + suffix, IsAdmin = false,
            IsSuperAdmin = false, Language = "ar", CurrentBranchId = branch,
            AllowedBranchIds = new[] { branch }, AllBranchIds = new[] { branch },
            TraceId = "test-trace"
        };
    }

    [Fact]
    public async Task Marks_save_unmark_and_survive_reload_in_four_sections()
    {
        var actor = await _db.AdminActorAsync();
        var f = await ClosedShiftAsync("1");
        var treasury = _db.TreasuryService();

        var report = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.True(report.CanAudit);
        Assert.Equal(ShiftStatuses.Closed, report.Shift.Status);
        Assert.Equal(ShiftReviewStatuses.Pending, report.Shift.ReviewStatus);

        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Collections, f.LineKey, true);
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Expenses, f.ExpenseKey, true);
        var cash = await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.CashCounts, f.CashKey, true);
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Meters, f.MeterKey, true);
        Assert.True(cash.IsMarked);
        Assert.Equal(actor.Username, cash.MarkedByName);

        // إعادة تحميل التقرير: العلامات باقية على نفس الصفوف بهوياتها.
        var reloaded = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.True(reloaded.Lines.Single(l => l.AuditKey == f.LineKey).AuditMarked);
        Assert.True(reloaded.Expenses.Single(e => e.AuditKey == f.ExpenseKey).AuditMarked);
        var count = reloaded.CashCounts.Single(c => c.TreasuryId == f.TreasuryId);
        Assert.True(count.AuditMarked);
        Assert.Equal(actor.Username, count.AuditMarkedByName);
        Assert.NotNull(count.AuditMarkedAt);
        var meter = reloaded.Meters.Single(m => m.AssetId == f.AssetId);
        Assert.True(meter.AuditMarked);
        Assert.Equal(actor.Username, meter.AuditMarkedByName);
        Assert.NotNull(meter.AuditMarkedAt);

        // الإلغاء قبل الاعتماد يحفظ فوراً ويبقى بعد إعادة التحميل.
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Collections, f.LineKey, false);
        var afterUnmark = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        var line = afterUnmark.Lines.Single(l => l.AuditKey == f.LineKey);
        Assert.False(line.AuditMarked);
        Assert.Equal(actor.Username, line.AuditMarkedByName);
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Meters, f.MeterKey, false);
        var meterAfter = (await treasury.GetShiftReportAsync(actor, f.ShiftId))
            .Meters.Single(m => m.AssetId == f.AssetId);
        Assert.False(meterAfter.AuditMarked);
        Assert.Equal(actor.Username, meterAfter.AuditMarkedByName);
        Assert.NotNull(meterAfter.AuditMarkedAt);

        // مفتاح مخترع أو من قسم آخر مرفوض.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
                ShiftAuditSections.Collections, f.ExpenseKey, true));
    }

    [Fact]
    public async Task Marks_save_unmark_and_survive_reload_tomorrow_and_idle()
    {
        var actor = await _db.AdminActorAsync();
        var f = await ClosedShiftAsync("5");
        var treasury = _db.TreasuryService();
        var appointmentKey = "appointment:" + f.AppointmentId;

        var report = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Contains(report.TomorrowAppointments, a => a.Id == f.AppointmentId);

        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.TomorrowAppointments, appointmentKey, true);
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.TomorrowBookings, "confirmed", true);
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.TomorrowBookings, "unconfirmed", true);
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.IdleCustomers, "idle_customers", true);

        var reloaded = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        var appointment = reloaded.TomorrowAppointments
            .Single(a => a.Id == f.AppointmentId);
        Assert.True(appointment.AuditMarked);
        Assert.Equal(actor.Username, appointment.AuditMarkedByName);
        Assert.NotNull(appointment.AuditMarkedAt);
        Assert.True(reloaded.TomorrowBookingsConfirmedAuditMarked);
        Assert.True(reloaded.TomorrowBookingsUnconfirmedAuditMarked);
        Assert.True(reloaded.IdleCustomersAuditMarked);
        Assert.Equal(actor.Username, reloaded.IdleCustomersAuditMarkedByName);

        // الإلغاء قبل الاعتماد، ومفتاح موعد مخترع مرفوض.
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.IdleCustomers, "idle_customers", false);
        Assert.False((await treasury.GetShiftReportAsync(actor, f.ShiftId))
            .IdleCustomersAuditMarked);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
                ShiftAuditSections.TomorrowAppointments,
                "appointment:" + Guid.CreateVersion7(), true));

        // بلا صلاحية Audit لا تصله العلامات الجديدة.
        var viewer = await UserWithAsync("5V", f.Branch, ActionCodes.View);
        var viewerReport = await treasury.GetShiftReportAsync(viewer, f.ShiftId);
        Assert.All(viewerReport.TomorrowAppointments, a =>
        {
            Assert.False(a.AuditMarked);
            Assert.Null(a.AuditMarkedByName);
        });
        Assert.False(viewerReport.TomorrowBookingsConfirmedAuditMarked);
        Assert.False(viewerReport.IdleCustomersAuditMarked);

        // بعد اعتماد المراجعة تُقفل العلامات الجديدة كالأقسام الأربعة.
        await treasury.ReviewShiftAsync(actor, f.ShiftId);
        var locked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
                ShiftAuditSections.TomorrowAppointments, appointmentKey, false));
        Assert.Equal("validation.shift_audit_locked", locked.Code);
    }

    [Fact]
    public async Task Audit_permission_is_separate_and_enforced_on_server()
    {
        var f = await ClosedShiftAsync("2");
        var treasury = _db.TreasuryService();
        var admin = await _db.AdminActorAsync();
        await treasury.SetShiftAuditMarkAsync(admin, f.ShiftId,
            ShiftAuditSections.CashCounts, f.CashKey, true);
        await treasury.SetShiftAuditMarkAsync(admin, f.ShiftId,
            ShiftAuditSections.Meters, f.MeterKey, true);

        // عرض الشفتات فقط بلا Audit: لا يرى العلامة ولا يقدر يعلّم.
        var viewer = await UserWithAsync("2V", f.Branch, ActionCodes.View);
        var report = await treasury.GetShiftReportAsync(viewer, f.ShiftId);
        Assert.False(report.CanAudit);
        Assert.All(report.CashCounts, c => Assert.False(c.AuditMarked));
        Assert.All(report.Lines, l =>
        {
            Assert.Null(l.AuditKey);
            Assert.False(l.AuditMarked);
        });
        Assert.All(report.Expenses, e => Assert.Null(e.AuditKey));
        Assert.All(report.Meters, m =>
        {
            Assert.False(m.AuditMarked);
            Assert.Null(m.AuditMarkedByName);
            Assert.Null(m.AuditMarkedAt);
        });
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            treasury.SetShiftAuditMarkAsync(viewer, f.ShiftId,
                ShiftAuditSections.CashCounts, f.CashKey, false));

        // عرض + Audit: يرى ويعلّم ويلغي.
        var auditor = await UserWithAsync("2A", f.Branch,
            ActionCodes.View, ActionCodes.Audit);
        var auditReport = await treasury.GetShiftReportAsync(auditor, f.ShiftId);
        Assert.True(auditReport.CanAudit);
        Assert.True(auditReport.CashCounts
            .Single(c => c.TreasuryId == f.TreasuryId).AuditMarked);
        Assert.True(auditReport.Meters
            .Single(m => m.AssetId == f.AssetId).AuditMarked);
        await treasury.SetShiftAuditMarkAsync(auditor, f.ShiftId,
            ShiftAuditSections.CashCounts, f.CashKey, false);
    }

    [Fact]
    public async Task Open_shift_rejects_and_reviewed_shift_locks_marks()
    {
        var actor = await _db.AdminActorAsync();
        var treasury = _db.TreasuryService();

        // شفت مفتوح: لا علامات ولا مفاتيح ولا CanAudit في بيانات التقرير
        // حتى لمن له الصلاحية، والسيرفر يرفض حفظ أي علامة.
        var open = await ClosedShiftAsync("3O", close: false);
        var openReport = await treasury.GetShiftReportAsync(actor, open.ShiftId);
        Assert.False(openReport.CanAudit);
        Assert.All(openReport.Lines, l =>
        {
            Assert.Null(l.AuditKey);
            Assert.False(l.AuditMarked);
            Assert.Null(l.AuditMarkedByName);
            Assert.Null(l.AuditMarkedAt);
        });
        Assert.All(openReport.Expenses, e =>
        {
            Assert.Null(e.AuditKey);
            Assert.False(e.AuditMarked);
            Assert.Null(e.AuditMarkedByName);
            Assert.Null(e.AuditMarkedAt);
        });
        Assert.All(openReport.CashCounts, c =>
        {
            Assert.False(c.AuditMarked);
            Assert.Null(c.AuditMarkedByName);
            Assert.Null(c.AuditMarkedAt);
        });
        Assert.All(openReport.Meters, m =>
        {
            Assert.False(m.AuditMarked);
            Assert.Null(m.AuditMarkedByName);
            Assert.Null(m.AuditMarkedAt);
        });
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            treasury.SetShiftAuditMarkAsync(actor, open.ShiftId,
                ShiftAuditSections.CashCounts, open.CashKey, true));
        Assert.Equal("validation.shift_audit_not_under_review", ex.Code);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            treasury.SetShiftAuditMarkAsync(actor, open.ShiftId,
                ShiftAuditSections.Meters, open.MeterKey, true));

        // مغلق تحت المراجعة ثم اعتماد: العلامة تبقى ظاهرة والسيرفر يرفض التعديل.
        var f = await ClosedShiftAsync("3");
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Expenses, f.ExpenseKey, true);
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Meters, f.MeterKey, true);
        await treasury.ReviewShiftAsync(actor, f.ShiftId);
        var reviewed = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.True(reviewed.CanAudit);
        Assert.Equal(ShiftReviewStatuses.Reviewed, reviewed.Shift.ReviewStatus);
        Assert.True(reviewed.Expenses.Single(e => e.AuditKey == f.ExpenseKey).AuditMarked);
        var reviewedMeter = reviewed.Meters.Single(m => m.AssetId == f.AssetId);
        Assert.True(reviewedMeter.AuditMarked);
        Assert.Equal(actor.Username, reviewedMeter.AuditMarkedByName);
        Assert.NotNull(reviewedMeter.AuditMarkedAt);
        var locked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
                ShiftAuditSections.Expenses, f.ExpenseKey, false));
        Assert.Equal("validation.shift_audit_locked", locked.Code);
        var meterLocked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
                ShiftAuditSections.Meters, f.MeterKey, false));
        Assert.Equal("validation.shift_audit_locked", meterLocked.Code);

        // إعادة الفتح: تختفي العلامات من بيانات التقرير تماماً ويرفض السيرفر
        // التعديل، ثم الإغلاق من جديد يعيدها مغلقاً تحت المراجعة فتُعدَّل.
        await treasury.ReopenShiftAsync(actor, f.ShiftId, "إعادة مراجعة Audit");
        var reopened = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.False(reopened.CanAudit);
        Assert.All(reopened.Lines, l => Assert.Null(l.AuditKey));
        Assert.All(reopened.Expenses, e =>
        {
            Assert.Null(e.AuditKey);
            Assert.False(e.AuditMarked);
            Assert.Null(e.AuditMarkedByName);
        });
        Assert.All(reopened.CashCounts, c => Assert.False(c.AuditMarked));
        Assert.All(reopened.Meters, m =>
        {
            Assert.False(m.AuditMarked);
            Assert.Null(m.AuditMarkedByName);
            Assert.Null(m.AuditMarkedAt);
        });
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
                ShiftAuditSections.Expenses, f.ExpenseKey, false));
        await treasury.CloseShiftAsync(actor, f.ShiftId, new List<ShiftCashCountInput>
        { new() { TreasuryId = f.TreasuryId, CountedCash = 140 } });
        var unmarked = await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Expenses, f.ExpenseKey, false);
        Assert.False(unmarked.IsMarked);
    }

    [Fact]
    public async Task Closed_shift_with_legacy_none_review_status_shows_and_edits_marks()
    {
        var actor = await _db.AdminActorAsync();
        var f = await ClosedShiftAsync("4");
        var treasury = _db.TreasuryService();

        // شفت مغلق فعلياً بقيمة مراجعة قديمة (none) — كما في SHIFT-2026-0001:
        // لا يختفي المربع بسببها، ويبقى قابلاً للتعديل ما لم تُعتمد المراجعة.
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE cashier_shifts SET review_status = 'none' WHERE id = @id",
                new { id = f.ShiftId });

        var report = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Equal(ShiftStatuses.Closed, report.Shift.Status);
        Assert.Equal(ShiftReviewStatuses.None, report.Shift.ReviewStatus);
        Assert.True(report.CanAudit);
        Assert.Equal(f.LineKey,
            report.Lines.Single(l => l.AuditKey == f.LineKey).AuditKey);
        Assert.Equal(f.ExpenseKey,
            report.Expenses.Single(e => e.AuditKey == f.ExpenseKey).AuditKey);

        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Collections, f.LineKey, true);
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Expenses, f.ExpenseKey, true);
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.CashCounts, f.CashKey, true);
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Meters, f.MeterKey, true);

        var reloaded = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.True(reloaded.CanAudit);
        Assert.True(reloaded.Lines.Single(l => l.AuditKey == f.LineKey).AuditMarked);
        Assert.True(reloaded.Expenses
            .Single(e => e.AuditKey == f.ExpenseKey).AuditMarked);
        Assert.True(reloaded.CashCounts
            .Single(c => c.TreasuryId == f.TreasuryId).AuditMarked);
        Assert.True(reloaded.Meters.Single(m => m.AssetId == f.AssetId).AuditMarked);

        // بلا صلاحية Audit لا تصله العلامات ولا المفاتيح حتى في هذه الحالة.
        var viewer = await UserWithAsync("4V", f.Branch, ActionCodes.View);
        var viewerReport = await treasury.GetShiftReportAsync(viewer, f.ShiftId);
        Assert.False(viewerReport.CanAudit);
        Assert.All(viewerReport.Lines, l => Assert.Null(l.AuditKey));
        Assert.All(viewerReport.Expenses, e => Assert.Null(e.AuditKey));
        Assert.All(viewerReport.CashCounts, c => Assert.False(c.AuditMarked));
        Assert.All(viewerReport.Meters, m => Assert.False(m.AuditMarked));
    }
}
