using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تثبيت تقارير الشفتات (0345): لقطة كاملة عند الإغلاق تطابق الحي ثم لا
/// تتغير بتعديل لاحق، لقطة نهائية عند الاعتماد مع بقاء لقطة الإغلاق،
/// إعادة الفتح عرض حي والجيل محفوظ وإعادة الإغلاق جيل جديد، القديم
/// يثبت بشكله الحالي عند أول فتح، علامات Audit فوق اللقطة بمفاتيحها،
/// وتقنيع الإدارة العليا عند العرض.
/// </summary>
public sealed class ShiftReportSnapshotTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ShiftReportSnapshotTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid Warehouse, Partner Customer,
        Guid ShiftId);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("RS-B-" + suffix, "فرع لقطة تقرير " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("RS-W-" + suffix,
            "مخزن لقطة تقرير " + suffix, branch);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "RS-C-" + suffix, NameAr = "عميل لقطة تقرير " + suffix });
        await _db.TreasuryRepo.CreateTreasuryAsync(Guid.CreateVersion7(),
            new TreasuryInput
            {
                BranchId = branch, Code = "RS-T-" + suffix,
                NameAr = "خزينة لقطة تقرير " + suffix, TreasuryType = TreasuryTypes.Cash,
                AccountId = chart["1101"].Id
            }, actor.UserId);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        return new Fixture(branch, warehouse, customer, shift.Id);
    }

    private async Task<(Guid BookingId, Guid LineId)> ExecutedBookingAsync(
        Fixture f, string suffix, Guid? employeeId = null)
    {
        var actor = await _db.AdminActorAsync();
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "RS-U-" + suffix, NameAr = "وحدة لقطة " + suffix });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "RS-SV-" + suffix, NameAr = "خدمة لقطة " + suffix,
            ItemType = "SERVICE", BaseUnitId = unit.Id,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        await SqlAsync("UPDATE items SET execution_mode = 'direct' WHERE id = @id",
            new { id = item.Id });
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = f.Branch, BookingDate = DateTime.Today,
            CustomerId = f.Customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId,
                    WarehouseId = f.Warehouse, Quantity = 10, UnitPrice = 10
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);
        await SqlAsync("UPDATE bookings SET deposit_amount = 80 WHERE id = @id",
            new { id = booking.Id });
        var lineId = await ScalarAsync<Guid>(
            "SELECT id FROM booking_lines WHERE booking_id = @id ORDER BY line_no LIMIT 1",
            new { id = booking.Id });
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = lineId, Quantity = 6, EmployeeId = employeeId });
        return (booking.Id, lineId);
    }

    [Fact]
    public async Task Close_review_reopen_reclose_generations()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("GEN");
        await ExecutedBookingAsync(f, "GEN");
        var treasury = _db.TreasuryService();

        var live = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Null(live.SnapshotCapturedAt);
        Assert.Equal(60m, live.RevenuesTotal);

        await treasury.CloseShiftAsync(actor, f.ShiftId);
        var closed = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Equal("close", closed.SnapshotSource);
        Assert.Equal(1, closed.SnapshotGeneration);
        Assert.NotNull(closed.SnapshotCapturedAt);
        Assert.Equal(live.RevenuesTotal, closed.RevenuesTotal);
        Assert.Equal(live.CollectionsTotal, closed.CollectionsTotal);
        Assert.Equal(live.ExpensesTotal, closed.ExpensesTotal);

        // تعديل اسم العميل بعد الإغلاق لا يغير التقرير المثبت.
        await SqlAsync("UPDATE customers SET name_ar = 'اسم معدل لاحقاً' WHERE id = @id",
            new { id = f.Customer.Id });
        var afterRename = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Contains(afterRename.Lines,
            l => l.CustomerName == "عميل لقطة تقرير GEN");
        Assert.DoesNotContain(afterRename.Lines,
            l => l.CustomerName == "اسم معدل لاحقاً");

        // علامة Audit فوق اللقطة بمفتاح السطر الثابت وتبقى بعد إعادة التحميل.
        var lineKey = afterRename.Lines.First(l => l.AuditKey is not null).AuditKey!;
        await treasury.SetShiftAuditMarkAsync(actor, f.ShiftId,
            ShiftAuditSections.Collections, lineKey, true);
        var marked = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.True(marked.Lines.Single(l => l.AuditKey == lineKey).AuditMarked);

        // اعتماد المراجعة: لقطة نهائية جيل ثانٍ ولقطة الإغلاق محفوظة.
        await treasury.ReviewShiftAsync(actor, f.ShiftId);
        var reviewed = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Equal("review", reviewed.SnapshotSource);
        Assert.Equal(2, reviewed.SnapshotGeneration);
        Assert.Equal(60m, reviewed.RevenuesTotal);
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM shift_report_snapshots WHERE shift_id = @id",
            new { id = f.ShiftId }));

        // إعادة الفتح: عرض حي بالاسم المعدل، والأجيال محفوظة غير حالية.
        await treasury.ReopenShiftAsync(actor, f.ShiftId, "فحص لقطة تقرير");
        var reopened = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Null(reopened.SnapshotCapturedAt);
        Assert.Contains(reopened.Lines, l => l.CustomerName == "اسم معدل لاحقاً");
        Assert.Equal(0, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM shift_report_snapshots
            WHERE shift_id = @id AND is_current
            """, new { id = f.ShiftId }));

        // إعادة الإغلاق: جيل جديد ثالث وكل الأجيال محفوظة.
        await treasury.CloseShiftAsync(actor, f.ShiftId);
        var reclosed = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Equal(3, reclosed.SnapshotGeneration);
        Assert.Equal(3, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM shift_report_snapshots WHERE shift_id = @id",
            new { id = f.ShiftId }));
    }

    [Fact]
    public async Task Legacy_shift_freezes_as_is_on_first_open()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("LEG");
        await ExecutedBookingAsync(f, "LEG");
        var treasury = _db.TreasuryService();
        await treasury.CloseShiftAsync(actor, f.ShiftId);

        // محاكاة شفت قديم قبل التثبيت: لا لقطة له.
        await SqlAsync("DELETE FROM shift_report_snapshots WHERE shift_id = @id",
            new { id = f.ShiftId });

        var first = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Equal("legacy_first_open", first.SnapshotSource);
        Assert.NotNull(first.SnapshotCapturedAt);
        Assert.Equal(60m, first.RevenuesTotal);

        await SqlAsync("UPDATE customers SET name_ar = 'اسم بعد التثبيت' WHERE id = @id",
            new { id = f.Customer.Id });
        var second = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Equal(first.SnapshotCapturedAt, second.SnapshotCapturedAt);
        Assert.Contains(second.Lines, l => l.CustomerName == "عميل لقطة تقرير LEG");
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM shift_report_snapshots WHERE shift_id = @id",
            new { id = f.ShiftId }));
    }

    [Fact]
    public async Task Senior_name_masked_at_snapshot_display()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("SEN");
        var employeeId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO employees (id, code, name_ar, is_senior_management)
            VALUES (@id, 'RS-SEN-1', 'مدير سري لقطة', true)
            """, new { id = employeeId });
        await ExecutedBookingAsync(f, "SEN", employeeId);
        var treasury = _db.TreasuryService();
        await treasury.CloseShiftAsync(actor, f.ShiftId);

        // اللقطة تحفظ الاسم الحقيقي كما وقت الإغلاق…
        var json = await ScalarAsync<string>("""
            SELECT report_json::text FROM shift_report_snapshots
            WHERE shift_id = @id AND is_current
            """, new { id = f.ShiftId });
        Assert.Contains("مدير سري لقطة", json);

        // …والعرض بلا صلاحية الإدارة العليا يقنّعه.
        var report = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.DoesNotContain(report.Lines, l => l.EmployeeName == "مدير سري لقطة");
        Assert.Contains(report.Lines, l => l.EmployeeName == "موظف إدارة عليا");
    }


    [Fact]
    public async Task Shared_name_non_senior_not_masked_in_snapshot()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("SHR");
        var nonSeniorId = Guid.CreateVersion7();
        var seniorId = Guid.CreateVersion7();
        var uniqueSeniorId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO employees (id, code, name_ar, is_senior_management, branch_id)
            VALUES (@nonSeniorId, 'RS-SHR-1', 'سندس مشتركة لقطة', false, @branch),
                   (@seniorId, 'RS-SHR-2', 'سندس مشتركة لقطة', true, NULL),
                   (@uniqueSeniorId, 'RS-SHR-3', 'مدير فريد لقطة', true, NULL)
            """, new { nonSeniorId, seniorId, uniqueSeniorId, branch = f.Branch });
        await SqlAsync("""
            INSERT INTO employee_branches (employee_id, branch_id)
            VALUES (@nonSeniorId, @branch)
            """, new { nonSeniorId, branch = f.Branch });
        // تنفيذ وموعد غد لغير المحجوبة، وموعد غد للمحجوبة بنفس الاسم.
        await ExecutedBookingAsync(f, "SHR", nonSeniorId);
        await SqlAsync("""
            INSERT INTO appointments (branch_id, employee_id, starts_at, ends_at)
            VALUES (@branch, @nonSeniorId,
                    (CURRENT_DATE + 1) + time '10:00',
                    (CURRENT_DATE + 1) + time '16:00'),
                   (@branch, @seniorId,
                    (CURRENT_DATE + 1) + time '11:00',
                    (CURRENT_DATE + 1) + time '17:00')
            """, new { branch = f.Branch, nonSeniorId, seniorId });
        // نص حر: الاسم المشترك لا يُقنَّع واسم المحجوب الفريد يُقنَّع.
        var supplierId = await ScalarAsync<Guid>("""
            INSERT INTO suppliers (code, name_ar)
            VALUES ('RS-SHR-S', 'مورد اسم مشترك') RETURNING id
            """, new { });
        var accountId = await ScalarAsync<Guid>("""
            INSERT INTO accounts (code, name_ar, path, account_type)
            VALUES ('RS-SHR-A', 'حساب اسم مشترك', '/RS-SHR-A/', 'expense')
            RETURNING id
            """, new { });
        var expenseId = await ScalarAsync<Guid>("""
            INSERT INTO operating_expenses
                (branch_id, doc_date, supplier_id, notes, total_amount, status)
            VALUES (@branch, CURRENT_DATE, @supplierId,
                    'سلمتها سندس مشتركة لقطة وراجعها مدير فريد لقطة', 10, 'DRAFT')
            RETURNING id
            """, new { branch = f.Branch, supplierId });
        await SqlAsync("""
            INSERT INTO operating_expense_lines
                (expense_id, line_no, account_id, description, quantity,
                 unit_price, amount)
            VALUES (@expenseId, 1, @accountId, 'بيان', 1, 10, 10)
            """, new { expenseId, accountId });

        var treasury = _db.TreasuryService();
        await treasury.CloseShiftAsync(actor, f.ShiftId);
        var report = await treasury.GetShiftReportAsync(actor, f.ShiftId);

        Assert.Contains(report.Lines,
            l => l.EmployeeId == nonSeniorId
                 && l.EmployeeName == "سندس مشتركة لقطة");
        Assert.Contains(report.TomorrowAppointments,
            a => a.EmployeeId == nonSeniorId
                 && a.EmployeeName == "سندس مشتركة لقطة");
        Assert.Contains(report.TomorrowAppointments,
            a => a.EmployeeId == seniorId
                 && a.EmployeeName == "موظف إدارة عليا");
        Assert.Single(report.Expenses);
        var description = report.Expenses[0].Description!;
        Assert.Contains("سندس مشتركة لقطة", description);
        Assert.DoesNotContain("مدير فريد لقطة", description);
        Assert.Contains("موظف إدارة عليا", description);

        // لقطة قديمة بلا معرفات صريحة: يُستنتج الموظف من مصدر السطر
        // فتتصحح عند العرض بلا مسّ لباقي المحفوظ.
        await SqlAsync("""
            UPDATE shift_report_snapshots
            SET report_json = regexp_replace(
                    regexp_replace(report_json::text,
                        '"EmployeeId":"[^"]+",', '', 'g'),
                    '"ComplaintEmployeeId":"[^"]+",', '', 'g')::jsonb
            WHERE shift_id = @id AND is_current
            """, new { id = f.ShiftId });
        var legacy = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Contains(legacy.TomorrowAppointments,
            a => a.EmployeeName == "سندس مشتركة لقطة");
        Assert.Contains(legacy.TomorrowAppointments,
            a => a.EmployeeName == "موظف إدارة عليا");
        Assert.Contains(legacy.Lines,
            l => l.EmployeeName == "سندس مشتركة لقطة");
    }

    private static async Task SqlAsync(string sql, object args)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync(sql, args);
    }

    private static async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return (await connection.ExecuteScalarAsync<T>(sql, args))!;
    }
}
