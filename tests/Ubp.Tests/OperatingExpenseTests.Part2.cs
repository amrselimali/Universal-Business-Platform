using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من OperatingExpenseTests — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class OperatingExpenseTests
{
    /// <summary>
    /// مصروف تشغيلي **مسودة** أُنشئ داخل الشفت: يُرحَّل تلقائيًا مع «اعتماد المراجعة»
    /// (قيد المصروف + سند الصرف + قيده، ومربوطًا بالشفت)، ويبقى أثره في حركة الشفت
    /// والفرق صفرًا قبل الاعتماد وبعده — بلا خصم مزدوج ولا اختفاء (0227).
    /// </summary>
    [Fact]
    public async Task Draft_expense_inside_shift_is_posted_with_review_approval()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await TreasuryFixtures.MapDefaultsAsync(_db, actor, chart);
        var branch = await _db.CreateBranchAsync("EXP-B-31", "فرع اعتماد 31");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier, new PartnerInput
        { Code = "EXP-S-31", NameAr = "مورد اعتماد 31" });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "EXP-C-31", NameAr = "عميل اعتماد 31" });

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "EXP-T-31", NameAr = "خزينة اعتماد 31",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            FollowInShift = true
        }, actor.UserId);
        var cash = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(cash, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);

        // رصيد افتتاحي مُرحّل (أول المدة).
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 100000);

        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });

        // تحصيل نقدي 150 داخل الشفت (قيده مسودة).
        var receipt = await shifts.CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Receipt, BranchId = branch, DocDate = DateTime.Today,
            PartyType = "C", PartyId = customer.Id, PartyName = customer.NameAr,
            TreasuryId = treasuryId,
            Lines = { new VoucherLineInput { TreasuryMethodId = cash, Amount = 150 } }
        });
        await shifts.PostVoucherAsync(actor, receipt.Id);

        // مصروف مسودة 100 من نفس الخزينة (بلا سند/قيد بعد).
        var expense = await _db.OperatingExpenses().CreateAsync(actor, new OperatingExpenseInput
        {
            BranchId = branch, DocDate = DateTime.Today, SupplierId = supplier.Id,
            TreasuryId = treasuryId, TreasuryMethodId = cash,
            Lines = { ExpenseLine(chart["5300"], 1, 100) }
        });

        var before = (await shifts.GetShiftReportAsync(actor, shift.Id)).CashCounts
            .Single(c => c.TreasuryId == treasuryId);
        Assert.Equal(50m, before.Movement);
        // «النقد المتوقع» = أول المدة (100,000) + حركة اليوم (50).
        Assert.Equal(100050m, before.ExpectedCash);

        // المصروف المسودة يظهر في «الحركات المسودة» التي ستُرحَّل مع الاعتماد.
        var draftsBefore = await shifts.ListDraftPostingsAsync(actor, shift.Id);
        Assert.Contains(draftsBefore,
            d => d.SourceType == "operating_expense" && d.Amount == 100m);

        // إغلاق بعدّ 100,050 (مطابق للمتوقع: لا فرق).
        await shifts.CloseShiftAsync(actor, shift.Id, new List<ShiftCashCountInput>
        { new() { TreasuryId = treasuryId, CountedCash = 100050 } });
        var closed = (await shifts.GetShiftReportAsync(actor, shift.Id)).CashCounts
            .Single(c => c.TreasuryId == treasuryId);
        Assert.Equal(0m, closed.Variance ?? 0m);

        // اعتماد المراجعة يرحّل المصروف تلقائيًا.
        await shifts.ReviewShiftAsync(actor, shift.Id);

        var posted = (await _db.OperatingExpenses().GetAsync(actor, expense.Id))!;
        Assert.Equal(OperatingExpenseStatuses.Posted, posted.Status);
        Assert.NotNull(posted.JournalEntryId);
        Assert.NotNull(posted.VoucherId);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();

        var entry = await connection.QuerySingleAsync<(string Status, Guid? ShiftId)>(
            "SELECT status, shift_id FROM journal_entries WHERE id = @id",
            new { id = posted.JournalEntryId });
        Assert.Equal("posted", entry.Status);
        Assert.Equal(shift.Id, entry.ShiftId);

        var voucher = await connection.QuerySingleAsync<(string Status, Guid? ShiftId,
            Guid? EntryId, decimal Total)>(
            "SELECT status, shift_id, journal_entry_id, total_amount FROM vouchers WHERE id = @id",
            new { id = posted.VoucherId });
        Assert.Equal("posted", voucher.Status);
        Assert.Equal(shift.Id, voucher.ShiftId);
        Assert.Equal(100m, voucher.Total);

        var expenseLines = (await connection.QueryAsync<(string Code, decimal Debit, decimal Credit)>(
            """
            SELECT a.code, l.debit, l.credit FROM journal_entry_lines l
            JOIN accounts a ON a.id = l.account_id WHERE l.entry_id = @id
            """, new { id = posted.JournalEntryId })).ToList();
        Assert.Contains(expenseLines, l => l.Code == "5300" && l.Debit == 100m);
        Assert.Contains(expenseLines, l => l.Code == "2100" && l.Credit == 100m);

        var payLines = (await connection.QueryAsync<(string Code, decimal Debit, decimal Credit)>(
            """
            SELECT a.code, l.debit, l.credit FROM journal_entry_lines l
            JOIN accounts a ON a.id = l.account_id WHERE l.entry_id = @id
            """, new { id = voucher.EntryId!.Value })).ToList();
        Assert.Contains(payLines, l => l.Code == "2100" && l.Debit == 100m);
        Assert.Contains(payLines, l => l.Code == "1101" && l.Credit == 100m);

        // الأرصدة الشهرية (أساس ميزان المراجعة) تحتوي المصروف بعد الترحيل.
        var glDebit = await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(b.debit), 0) FROM gl_balances b
            JOIN accounts a ON a.id = b.account_id
            WHERE a.code = '5300' AND b.branch_id = @branch
            """, new { branch });
        Assert.Equal(100m, glDebit);

        // حركة الشفت والفرق لم يتغيّرا بعد الاعتماد (لا خصم مزدوج ولا اختفاء).
        var after = (await shifts.GetShiftReportAsync(actor, shift.Id)).CashCounts
            .Single(c => c.TreasuryId == treasuryId);
        Assert.Equal(50m, after.Movement);
        Assert.Equal(100050m, after.ExpectedCash);
        Assert.Equal(0m, after.Variance ?? 0m);

        // ولا مسودات متبقية على الشفت.
        Assert.Empty(await shifts.ListDraftPostingsAsync(actor, shift.Id));
    }

    /// <summary>
    /// ترحيل المصروف يدويًا **بعد إغلاق الشفت** (السلوك القديم / البيانات الموجودة):
    /// يصل القيد للأستاذ، وتبقى «حركة اليوم» و«النقد المتوقع» والفرق في تقرير الشفت كما هي
    /// (تُحسب من مستند المصروف لا من سند الصرف المتأخر) — 0227.
    /// </summary>
    [Fact]
    public async Task Posting_a_draft_expense_after_the_shift_close_keeps_movement_and_variance()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await TreasuryFixtures.MapDefaultsAsync(_db, actor, chart);
        var branch = await _db.CreateBranchAsync("EXP-B-32", "فرع اعتماد 32");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier, new PartnerInput
        { Code = "EXP-S-32", NameAr = "مورد اعتماد 32" });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "EXP-C-32", NameAr = "عميل اعتماد 32" });

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "EXP-T-32", NameAr = "خزينة اعتماد 32",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            FollowInShift = true
        }, actor.UserId);
        var cash = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(cash, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 100000);

        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        var receipt = await shifts.CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Receipt, BranchId = branch, DocDate = DateTime.Today,
            PartyType = "C", PartyId = customer.Id, PartyName = customer.NameAr,
            TreasuryId = treasuryId,
            Lines = { new VoucherLineInput { TreasuryMethodId = cash, Amount = 150 } }
        });
        await shifts.PostVoucherAsync(actor, receipt.Id);
        var expense = await _db.OperatingExpenses().CreateAsync(actor, new OperatingExpenseInput
        {
            BranchId = branch, DocDate = DateTime.Today, SupplierId = supplier.Id,
            TreasuryId = treasuryId, TreasuryMethodId = cash,
            Lines = { ExpenseLine(chart["5300"], 1, 100) }
        });

        await shifts.CloseShiftAsync(actor, shift.Id, new List<ShiftCashCountInput>
        { new() { TreasuryId = treasuryId, CountedCash = 100050 } });

        // ترحيل يدوي بعد الإغلاق (بدون اعتماد المراجعة بعد).
        var posted = await _db.OperatingExpenses().PostAsync(actor, expense.Id);
        Assert.Equal(OperatingExpenseStatuses.Posted, posted.Status);

        // تقرير الشفت المغلق لا يتغيّر: الحركة 50 والفرق صفر.
        var report = (await shifts.GetShiftReportAsync(actor, shift.Id)).CashCounts
            .Single(c => c.TreasuryId == treasuryId);
        Assert.Equal(50m, report.Movement);
        Assert.Equal(100050m, report.ExpectedCash);
        Assert.Equal(0m, report.Variance ?? 0m);

        // والقيد وصل للأستاذ فعلًا.
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var treasuryCredit = await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.credit - l.debit), 0)
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            JOIN accounts a ON a.id = l.account_id
            WHERE e.status = 'posted' AND l.branch_id = @branch AND a.code = '1101'
              AND l.entry_id = (SELECT journal_entry_id FROM vouchers WHERE id = @voucherId)
            """, new { branch, voucherId = posted.VoucherId });
        Assert.Equal(100m, treasuryCredit);
    }
}
