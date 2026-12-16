using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تفصيل كل رقم في فحص النقدية المتاحة عند الضغط عليه: مستنداته سطراً
/// سطراً بنفس حساب حارس الخزينة، ومجموع سطور كل مكوّن يقفل على رقمه
/// بلا فرق — بلا شفت، وداخل شفت مفتوح، وبعد عدّ شفت مقفول وحركة
/// بين الشفتات. أول المدة مرة واحدة وآخر المدة هو المتاح للصرف.
/// </summary>
public sealed partial class CashAvailabilityDetailTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public CashAvailabilityDetailTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid TreasuryId, Guid CashMethod,
        Partner Supplier, Dictionary<string, Account> Chart);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("CCD-B-" + suffix,
            "فرع تفصيل نقدية " + suffix);
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "CCD-S-" + suffix, NameAr = "مورد " + suffix });
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "CCD-T-" + suffix,
            NameAr = "خزينة تفصيل " + suffix, TreasuryType = TreasuryTypes.Cash,
            AccountId = chart["1101"].Id
        }, actor.UserId);
        var cash = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(cash, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        return new Fixture(branch, treasuryId, cash, supplier, chart);
    }

    private async Task<CashAvailabilityDetail> DetailAsync(ActorContext actor,
        Fixture f, string key) =>
        await _db.TreasuryService().CashAvailabilityDetailAsync(
            actor, f.Branch, f.TreasuryId, key);

    /// <summary>سطور التفصيل تقفل على الرقم المضغوط بلا أي فرق.</summary>
    private static void AssertCloses(CashAvailabilityDetail detail, decimal expected)
    {
        Assert.Equal(expected, detail.ExpectedAmount);
        Assert.Equal(expected, detail.LinesTotal);
        Assert.Equal(0m, detail.Difference);
    }

    private async Task InsertVoucherAsync(Fixture f, string docNo, decimal amount,
        string status = "posted")
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO vouchers (id, branch_id, doc_no, doc_date, status,
                voucher_type, party_type, party_id, party_name, treasury_id,
                total_amount)
            VALUES (@id, @branch, @docNo, CURRENT_DATE, @status, 'receipt',
                'C', @party, 'عميل تفصيل', @treasury, @amount)
            """, new
        {
            id = Guid.CreateVersion7(), branch = f.Branch, docNo, status,
            party = Guid.CreateVersion7(), treasury = f.TreasuryId, amount
        });
    }

    private async Task DraftExpenseAsync(ActorContext actor, Fixture f, decimal amount)
    {
        var input = new OperatingExpenseInput
        {
            BranchId = f.Branch, DocDate = DateTime.Today,
            SupplierId = f.Supplier.Id, TreasuryId = f.TreasuryId,
            TreasuryMethodId = f.CashMethod,
            Lines =
            {
                new OperatingExpenseLineInput
                {
                    AccountId = f.Chart["5300"].Id, Description = "مصروف مسودة",
                    Quantity = 1, UnitPrice = amount
                }
            }
        };
        var created = await _db.OperatingExpenses().CreateAsync(actor, input);
        Assert.Equal(OperatingExpenseStatuses.Draft, created.Status);
    }

    private async Task DraftJournalAsync(ActorContext actor, Fixture f,
        Guid debitAccount, Guid creditAccount, decimal amount, string description) =>
        await _db.JournalEntryService().CreateAsync(actor, new JournalEntryInput
        {
            JournalId = await _db.JournalIdByCodeAsync("GEN"),
            BranchId = f.Branch, EntryDate = DateTime.Today,
            Description = description,
            Lines =
            {
                new JournalEntryLineInput { AccountId = debitAccount, Debit = amount },
                new JournalEntryLineInput { AccountId = creditAccount, Credit = amount }
            }
        });

    /// <summary>
    /// أرقام صورة صاحب المشروع بلا شفت مفتوح: أول المدة ‎-11,417.88‎
    /// وقيود مسودة ‎12,232.88‎ وسندات بلا قيد ‎550‎ ومسودات مصروفات
    /// ‎-625‎ وآخر المدة المتاح ‎740‎ — وكل رقم مستنداته تقفل عليه.
    /// </summary>
    [Fact]
    public async Task No_shift_every_amount_details_its_documents_and_closes()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("1");
        var cash = f.Chart["1101"].Id;
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            f.Chart["4100"].Id, cash, 12000);
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            cash, f.Chart["4100"].Id, 582.12m);
        await DraftJournalAsync(actor, f, cash, f.Chart["5300"].Id,
            12232.88m, "قيد مسودة وارد");
        await InsertVoucherAsync(f, "CCD-V-1", 550, "draft");
        await DraftExpenseAsync(actor, f, 625);

        var branches = await _db.TreasuryService().CheckCashAvailabilityAsync(actor);
        var check = branches.Single(b => b.BranchId == f.Branch)
            .Treasuries.Single(t => t.TreasuryId == f.TreasuryId);
        Assert.False(check.HasOpenShift);
        Assert.Equal(-11417.88m, check.Opening);
        Assert.Equal(740m, check.Available);
        // أول المدة مرة واحدة: سطور العرض هي الحركات وحدها.
        Assert.Equal(3, check.Lines.Count(l => !l.IsOpening));

        var opening = await DetailAsync(actor, f, CashAvailabilityKeys.OpeningTotal);
        AssertCloses(opening, -11417.88m);
        Assert.Equal(2, opening.Lines.Count);
        Assert.All(opening.Lines, l =>
        {
            Assert.NotNull(l.Date);
            Assert.Equal("treasury.cash_check.doc.journal_entry", l.DocumentKey);
            Assert.Equal("treasury.cash_check.status.posted", l.StatusKey);
        });

        AssertCloses(await DetailAsync(actor, f,
            "treasury.cash_check.no_shift_draft_journal"), 12232.88m);
        var vouchers = await DetailAsync(actor, f,
            "treasury.cash_check.no_shift_vouchers");
        AssertCloses(vouchers, 550m);
        Assert.Equal("CCD-V-1", Assert.Single(vouchers.Lines).DocumentNo);
        var expenses = await DetailAsync(actor, f,
            "treasury.cash_check.draft_expenses");
        AssertCloses(expenses, -625m);
        Assert.Equal(-625m, Assert.Single(expenses.Lines).Amount);

        // آخر المدة يبيّن مكوّناته: أول المدة ثم الحركات، وكلها قابلة للضغط.
        var closing = await DetailAsync(actor, f, CashAvailabilityKeys.Closing);
        AssertCloses(closing, 740m);
        Assert.Equal(4, closing.Lines.Count);
        Assert.Equal(CashAvailabilityKeys.OpeningTotal, closing.Lines[0].DrillKey);
        Assert.All(closing.Lines, l => Assert.NotNull(l.DrillKey));
    }

    /// <summary>
    /// داخل شفت مفتوح بلا عدّ سابق: أول المدة مكوّناه (المرحّل
    /// ومسوداته) وحركة الشفت والقيود أثناءه — كلها تقفل على أرقامها.
    /// </summary>
    [Fact]
    public async Task Open_shift_every_amount_details_its_documents_and_closes()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("2");
        var cash = f.Chart["1101"].Id;
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            cash, f.Chart["4100"].Id, 1000);
        await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            cash, f.Chart["4100"].Id, 250);
        await DraftJournalAsync(actor, f, f.Chart["5300"].Id, cash, 100,
            "قيد مسودة أثناء الشفت");
        await InsertVoucherAsync(f, "CCD-V-2", 300);

        var branches = await _db.TreasuryService().CheckCashAvailabilityAsync(actor);
        var check = branches.Single(b => b.BranchId == f.Branch)
            .Treasuries.Single(t => t.TreasuryId == f.TreasuryId);
        Assert.True(check.HasOpenShift);
        Assert.Equal(1000m, check.Opening);
        Assert.Equal(1450m, check.Available);

        var opening = await DetailAsync(actor, f, CashAvailabilityKeys.OpeningTotal);
        AssertCloses(opening, 1000m);
        Assert.Equal(2, opening.Lines.Count);
        AssertCloses(await DetailAsync(actor, f,
            "treasury.cash_check.opening_ledger"), 1000m);
        AssertCloses(await DetailAsync(actor, f,
            "treasury.cash_check.opening_journal_drafts"), 0m);

        var shiftMovement = await DetailAsync(actor, f,
            "treasury.cash_check.shift_movement");
        AssertCloses(shiftMovement, 300m);
        Assert.Equal("CCD-V-2", Assert.Single(shiftMovement.Lines).DocumentNo);

        var journalMovement = await DetailAsync(actor, f,
            "treasury.cash_check.journal_movement");
        AssertCloses(journalMovement, 150m);
        Assert.Equal(2, journalMovement.Lines.Count);

        AssertCloses(await DetailAsync(actor, f,
            "treasury.cash_check.draft_expenses"), 0m);
        AssertCloses(await DetailAsync(actor, f, CashAvailabilityKeys.Closing),
            1450m);
    }
}
