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
    /// خزينة **شركة مشتركة**: متاحها معزول بفرع العملية (58e1856) — تحصيل
    /// فرع (150) لا يموّل صرف فرع آخر، ويُقبل الصرف (100) في فرع التحصيل.
    /// </summary>
    [Fact]
    public async Task Company_wide_treasury_cash_stays_in_the_branch_that_collected_it()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var expenseBranch = await _db.CreateBranchAsync("EXP-B-20", "فرع صرف 20");
        var cashBranch = await _db.CreateBranchAsync("EXP-B-21", "فرع تحصيل 21");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier, new PartnerInput
        { Code = "EXP-S-20", NameAr = "مورد صرف 20" });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "EXP-C-20", NameAr = "عميل تحصيل 20" });

        // خزينة عامة (is_company_wide) على حساب 1101 بلا أي رصيد مُرحّل.
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = expenseBranch, IsCompanyWide = true, Code = "EXP-T-20",
            NameAr = "خزينة عامة 20", TreasuryType = TreasuryTypes.Cash,
            AccountId = chart["1101"].Id, FollowInShift = true
        }, actor.UserId);
        var cash = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(cash, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);

        // شفتان مفتوحتان: فرع الصرف وفرع التحصيل.
        var shifts = _db.TreasuryService();
        await shifts.OpenShiftAsync(actor, new ShiftInput { NormalShift = true, BranchId = expenseBranch });
        await shifts.OpenShiftAsync(actor, new ShiftInput { NormalShift = true, BranchId = cashBranch });

        // تحصيل نقدي 150 في فرع التحصيل (قيده مسودة داخل الشفت).
        var receipt = await shifts.CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Receipt, BranchId = cashBranch, DocDate = DateTime.Today,
            PartyType = "C", PartyId = customer.Id, PartyName = customer.NameAr,
            TreasuryId = treasuryId,
            Lines = { new VoucherLineInput { TreasuryMethodId = cash, Amount = 150 } }
        });
        await shifts.PostVoucherAsync(actor, receipt.Id);

        var input = new OperatingExpenseInput
        {
            BranchId = expenseBranch, DocDate = DateTime.Today, SupplierId = supplier.Id,
            TreasuryId = treasuryId, TreasuryMethodId = cash,
            Lines = { ExpenseLine(chart["5300"], 1, 100) }
        };

        // عزل الفرع (58e1856): نقد فرع التحصيل لا يموّل صرف فرع آخر
        // حتى لو الخزينة عامة، فيُرفض الصرف من فرع بلا رصيد.
        var crossBranch = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, input));
        Assert.Equal("validation.expense_treasury_balance", crossBranch.Code);

        // 100 ≤ 150 ⇒ يُقبل في فرع التحصيل نفسه.
        input.BranchId = cashBranch;
        var saved = await _db.OperatingExpenses().CreateAsync(actor, input);
        Assert.Equal(100m, saved.TotalAmount);

        // 100 جديد > المتبقي (50) ⇒ يُرفض.
        input.Lines[0].UnitPrice = 100;
        var blocked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, input));
        Assert.Equal("validation.expense_treasury_balance", blocked.Code);
    }

    /// <summary>
    /// أثناء شفت مفتوح كل القيود مسودة (0220) — يجب أن يُحسب **صافي حركة اليوم** في رصيد
    /// الخزينة المتاح: تحصيل نقدي داخل الشفت يزيد المتاح فيُسمح بالصرف منه قبل اعتماد المراجعة.
    /// </summary>
    [Fact]
    public async Task Draft_collection_inside_open_shift_increases_the_available_balance()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("7");

        // استهلاك الرصيد المرحّل بالكامل بمصروف مسودة ⇒ المتاح صفر.
        await _db.OperatingExpenses().CreateAsync(actor, Paid(f, 100000));
        var blockedBefore = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, Paid(f, 5000)));
        Assert.Equal("validation.expense_treasury_balance", blockedBefore.Code);

        // شفت مفتوح + سند قبض 5,000: قيده مسودة غير مرحّل إلى الأستاذ.
        await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "EXP-C-7", NameAr = "عميل تحصيل 7" });
        var receipt = await _db.TreasuryService().CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Receipt, BranchId = f.Branch, DocDate = DateTime.Today,
            PartyType = "C", PartyId = customer.Id, PartyName = customer.NameAr,
            TreasuryId = f.TreasuryId,
            Lines = { new VoucherLineInput { TreasuryMethodId = f.CashMethod, Amount = 5000 } }
        });
        await _db.TreasuryService().PostVoucherAsync(actor, receipt.Id);

        // لم يُعتمد الشفت بعد: الأستاذ لا يعرف التحصيل، لكن المتاح يجب أن يشمل حركة اليوم.
        var ok = await _db.OperatingExpenses().CreateAsync(actor, Paid(f, 5000));

        Assert.Equal(5000m, ok.TotalAmount);
    }

    /// <summary>
    /// المصروف المسودة (بلا سند بعد) يجب أن يظهر في «حركة اليوم» ويخفض «النقد المتوقع»
    /// في تقرير الشفت — كان يُحسب في المتاح فقط ولا يظهر في تقرير الشفت.
    /// </summary>
    [Fact]
    public async Task Draft_expense_appears_in_shift_movement_and_expected_cash()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("EXP-B-22", "فرع حركة 22");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier, new PartnerInput
        { Code = "EXP-S-22", NameAr = "مورد حركة 22" });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "EXP-C-22", NameAr = "عميل حركة 22" });

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "EXP-T-22", NameAr = "خزينة حركة 22",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            FollowInShift = true
        }, actor.UserId);
        var cash = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(cash, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);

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

        var before = (await shifts.GetShiftReportAsync(actor, shift.Id)).CashCounts
            .Single(c => c.TreasuryId == treasuryId);
        Assert.Equal(150m, before.Movement);
        Assert.Equal(150m, before.ExpectedCash);

        // مصروف مسودة 100 من نفس الخزينة (بلا سند/قيد بعد).
        await _db.OperatingExpenses().CreateAsync(actor, new OperatingExpenseInput
        {
            BranchId = branch, DocDate = DateTime.Today, SupplierId = supplier.Id,
            TreasuryId = treasuryId, TreasuryMethodId = cash,
            Lines = { ExpenseLine(chart["5300"], 1, 100) }
        });

        var after = (await shifts.GetShiftReportAsync(actor, shift.Id)).CashCounts
            .Single(c => c.TreasuryId == treasuryId);
        Assert.Equal(50m, after.Movement);
        Assert.Equal(50m, after.ExpectedCash);
    }

}
