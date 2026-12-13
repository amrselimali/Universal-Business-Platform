using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من OperatingExpenseTests — حارس رصيد الخزينة والخصم المزدوج للمسودات القديمة.</summary>
public sealed partial class OperatingExpenseTests
{
    /// <summary>
    /// مسودة قديمة خرجت نقديتها في شفت سابق وانعكست في النقد المعدود عند إغلاقه،
    /// فهي مخصومة ضمناً في أول مدة الشفت الحالي — لا تُخصم ثانية في حارس الصرف.
    /// ومسودة جديدة داخل الشفت الحالي تُخصم مرة واحدة فتُرفض الزيادة عن المتبقي.
    /// </summary>
    [Fact]
    public async Task Old_draft_reflected_in_opening_cash_is_not_deducted_twice()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("40");
        var shifts = _db.TreasuryService();

        // شفت أول: أول المدة من الأستاذ 100,000، ومسودة 60,000 خرجت نقديتها فيه.
        var first = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await _db.OperatingExpenses().CreateAsync(actor, Paid(f, 60000));
        // الإغلاق بعدّ فعلي 40,000 (بعد خروج نقدية المسودة) — أول مدة الشفت التالي.
        await shifts.CloseShiftAsync(actor, first.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 40000 } });

        await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });

        // المتاح الفعلي 40,000: مصروف به يُقبل رغم بقاء المسودة القديمة بلا ترحيل
        // (قبل الإصلاح كان المتاح 40,000 − 60,000 = سالباً فيُرفض).
        var ok = await _db.OperatingExpenses().CreateAsync(actor, Paid(f, 40000));
        Assert.Equal(40000m, ok.TotalAmount);

        // المسودة الجديدة داخل الشفت الحالي حجزت المتبقي كله: أي صرف آخر يُرفض.
        var blocked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, Paid(f, 1)));
        Assert.Equal("validation.expense_treasury_balance", blocked.Code);
    }

    /// <summary>
    /// بلا شفت مفتوح يبقى السلوك كما هو: المسودة ليست في رصيد الأستاذ المرحّل،
    /// فتُخصم من المتاح مرة واحدة وتحجز قيمتها كاملة.
    /// </summary>
    [Fact]
    public async Task Draft_without_open_shift_still_reserves_its_amount()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("41");

        await _db.OperatingExpenses().CreateAsync(actor, Paid(f, 100000));

        var blocked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, Paid(f, 1)));
        Assert.Equal("validation.expense_treasury_balance", blocked.Code);
    }

    /// <summary>
    /// خزينة شركة مشتركة بشفتين مفتوحتين في فرعين: مسودة داخل شفت فرع تُخصم مرة
    /// واحدة من مجموع المتاح، فيُرفض صرف من الفرع الآخر يتجاوز المتبقي بعدها.
    /// </summary>
    [Fact]
    public async Task Company_wide_draft_in_one_branch_is_deducted_once_from_the_total()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branchA = await _db.CreateBranchAsync("EXP-B-42", "فرع مسودة 42");
        var branchB = await _db.CreateBranchAsync("EXP-B-43", "فرع صرف 43");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier, new PartnerInput
        { Code = "EXP-S-42", NameAr = "مورد مشترك 42" });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "EXP-C-42", NameAr = "عميل مشترك 42" });

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branchA, IsCompanyWide = true, Code = "EXP-T-42",
            NameAr = "خزينة مشتركة 42", TreasuryType = TreasuryTypes.Cash,
            AccountId = chart["1101"].Id, FollowInShift = true
        }, actor.UserId);
        var cash = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(cash, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);

        var shifts = _db.TreasuryService();
        await shifts.OpenShiftAsync(actor, new ShiftInput { NormalShift = true, BranchId = branchA });
        await shifts.OpenShiftAsync(actor, new ShiftInput { NormalShift = true, BranchId = branchB });

        // تحصيل نقدي 150 في فرع ب.
        var receipt = await shifts.CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Receipt, BranchId = branchB, DocDate = DateTime.Today,
            PartyType = "C", PartyId = customer.Id, PartyName = customer.NameAr,
            TreasuryId = treasuryId,
            Lines = { new VoucherLineInput { TreasuryMethodId = cash, Amount = 150 } }
        });
        await shifts.PostVoucherAsync(actor, receipt.Id);

        OperatingExpenseInput PaidIn(Guid branch, decimal amount) => new()
        {
            BranchId = branch, DocDate = DateTime.Today, SupplierId = supplier.Id,
            TreasuryId = treasuryId, TreasuryMethodId = cash,
            Lines = { ExpenseLine(chart["5300"], 1, amount) }
        };

        // مسودة 100 داخل شفت فرع أ تحجز من المجموع المشترك.
        await _db.OperatingExpenses().CreateAsync(actor, PaidIn(branchA, 100));

        // المتبقي 50: صرف 100 من فرع ب يُرفض، وصرف 50 يُقبل.
        var blocked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, PaidIn(branchB, 100)));
        Assert.Equal("validation.expense_treasury_balance", blocked.Code);
        var ok = await _db.OperatingExpenses().CreateAsync(actor, PaidIn(branchB, 50));
        Assert.Equal(50m, ok.TotalAmount);
    }
}
