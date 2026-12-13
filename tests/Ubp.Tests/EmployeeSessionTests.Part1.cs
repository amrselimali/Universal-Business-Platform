using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>سيناريوهات جلسة الموظف: التسجيل، التقرير، الترحيل مع المراجعة — الجزء الأول.</summary>
public sealed partial class EmployeeSessionTests
{
    [Fact]
    public async Task Session_inside_shift_stays_draft_then_posts_on_review()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("1");
        var session = await CreateSessionAsync(f, quantity: 2);

        Assert.Equal(400m, session.TotalAmount);
        Assert.Equal(EmployeeSessionStatuses.Draft, session.Status);

        // لا أثر في الأستاذ قبل اعتماد المراجعة، والقيد مسودة مربوطة بالشفت.
        Assert.Equal(0m, await GlDebitAsync(f.Chart["1150"].Id, f.Branch));
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            var row = await connection.QuerySingleAsync<(string Status, Guid? ShiftId)>(
                "SELECT status, shift_id FROM journal_entries " +
                "WHERE source_type = 'employee_session' AND source_id = @id",
                new { id = session.Id });
            Assert.Equal("draft", row.Status);
            Assert.Equal(f.ShiftId, row.ShiftId);
            // سطر المدين مربوط بالموظف (كشف حساب الموظف).
            var employeeLine = await connection.ExecuteScalarAsync<Guid?>(
                "SELECT employee_id FROM journal_entry_lines " +
                "WHERE entry_id = (SELECT id FROM journal_entries " +
                "  WHERE source_type = 'employee_session' AND source_id = @id) " +
                "AND debit > 0", new { id = session.Id });
            Assert.Equal(f.EmployeeId, employeeLine);
        }

        // التقرير: سطر إيراد + سطر تحصيل بنفس الموظف والخدمة والكمية.
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var rows = report.Lines.Where(l => l.Source is not null &&
                                           l.Source.StartsWith("جلسة موظف")).ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal("موظف جلسات 1", r.EmployeeName);
            Assert.Equal("خدمة جلسة 1", r.ItemName);
            Assert.Equal(2m, r.Quantity);
        });
        Assert.Contains(rows, r => r.Revenue == 400m && r.Collected == 0m);
        Assert.Contains(rows, r => r.Collected == 400m && r.Revenue == 0m);
        Assert.Equal(400m, report.CollectionsTotal);
        Assert.Equal(400m, report.RevenuesTotal);
        // التحصيل ليس نقدية: لا عدّ خزائن ولا حركة خزينة.
        Assert.Empty(report.CashCounts);
        var shift = await _db.TreasuryRepo.GetShiftAsync(f.ShiftId);
        Assert.Equal(400m, shift!.ReceiptsTotal);

        // إغلاق الشفت لا يرحّل شيئًا؛ الاعتماد هو الذي يرحّل.
        await CloseShiftAsync(f);
        Assert.Equal(0m, await GlDebitAsync(f.Chart["1150"].Id, f.Branch));
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);

        Assert.Equal(400m, await GlDebitAsync(f.Chart["1150"].Id, f.Branch));
        Assert.Equal(400m, await GlDebitAsync(f.Chart["4100"].Id, f.Branch) * -1);
        var posted = await _db.EmployeeSessionRepo.GetAsync(session.Id);
        Assert.Equal(EmployeeSessionStatuses.Posted, posted!.Status);
    }

    [Fact]
    public async Task Session_requires_an_open_shift()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("2", openShift: false);
        await Assert.ThrowsAsync<ValidationAppException>(() => _db.EmployeeSessions().CreateAsync(
            actor, new EmployeeSessionInput
            {
                BranchId = f.Branch, EmployeeId = f.EmployeeId, ItemId = f.ServiceId,
                Quantity = 2, UnitPrice = 200m
            }));
    }

    [Fact]
    public async Task Employee_from_another_branch_cannot_be_used()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("3");
        var otherBranch = await _db.CreateBranchAsync("ES-B-3X", "فرع آخر");
        var foreign = await _db.MasterData().SaveEmployeeAsync(actor, null, 0, new EmployeeInput
        {
            Code = "ES-E-3X", NameAr = "موظف فرع آخر", BranchId = otherBranch,
            Phone = "01000000399", JobTitle = "منفذ", IsServiceExecutor = true
        });

        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.EmployeeSessions().CreateAsync(actor, new EmployeeSessionInput
            {
                BranchId = f.Branch, EmployeeId = foreign.Id, ItemId = f.ServiceId,
                Quantity = 2, UnitPrice = 200m
            }));
        Assert.Equal("validation.employee_not_found", ex.Code);
    }

    /// <summary>الكمية إجبارية أكبر من صفر (1 وكسور مقبولة)، والسعر إجباري أكبر من صفر (تحقق الخادم) — 0280.</summary>
    [Fact]
    public async Task Quantity_must_be_greater_than_zero_and_price_must_be_positive()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("8");

        foreach (var badQuantity in new[] { 0m, -1m })
        {
            var quantityError = await Assert.ThrowsAsync<ValidationAppException>(() =>
                _db.EmployeeSessions().CreateAsync(actor, new EmployeeSessionInput
                {
                    BranchId = f.Branch, EmployeeId = f.EmployeeId, ItemId = f.ServiceId,
                    Quantity = badQuantity, UnitPrice = 200m
                }));
            Assert.Equal("validation.employee_session_quantity", quantityError.Code);
        }

        var oneSession = await CreateSessionAsync(f, quantity: 1);
        Assert.Equal(200m, oneSession.TotalAmount);
        var halfSession = await CreateSessionAsync(f, quantity: 0.5m);
        Assert.Equal(100m, halfSession.TotalAmount);

        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "ES-U-8F", NameAr = "وحدة بلا سعر" });
        var freeService = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "ES-S-8F", NameAr = "خدمة بلا سعر", BaseUnitId = unit.Id,
            ItemType = "SERVICE", DefaultPrice = 0m,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });

        var priceError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.EmployeeSessions().CreateAsync(actor, new EmployeeSessionInput
            {
                BranchId = f.Branch, EmployeeId = f.EmployeeId, ItemId = freeService.Id,
                Quantity = 2, UnitPrice = 0m
            }));
        Assert.Equal("validation.employee_session_price", priceError.Code);

        // سعر صغير جدًا يُقرَّب إجماليه لصفر ⇒ رفض واضح بدل خطأ قاعدة البيانات
        // (ck_journal_line_amounts يرفض أي سطر debit+credit = 0).
        var tinyService = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "ES-S-8T", NameAr = "خدمة بسعر صغير جدًا", BaseUnitId = unit.Id,
            ItemType = "SERVICE", DefaultPrice = 0.001m,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });

        var amountError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.EmployeeSessions().CreateAsync(actor, new EmployeeSessionInput
            {
                BranchId = f.Branch, EmployeeId = f.EmployeeId, ItemId = tinyService.Id,
                Quantity = 2, UnitPrice = 0.001m
            }));
        Assert.Equal("validation.employee_session_amount", amountError.Code);
    }
}
