using System.Reflection;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من OperatingExpenseTests — إصلاح رصيد الخزينة لكل فرع.</summary>
public sealed partial class OperatingExpenseTests
{
    /// <summary>مصروف بطريقة بحساب وسيط لا يُفحص على نقد الدرج.</summary>
    [Fact]
    public async Task Clearing_method_expense_is_not_checked_against_drawer_cash()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("44");
        var chart = await _db.SeedAccountingAsync();
        var card = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(card, new TreasuryMethodInput
        {
            TreasuryId = f.TreasuryId, Code = "CARD", NameAr = "بطاقة",
            ClearingAccountId = chart["4100"].Id
        }, actor.UserId);

        var input = Paid(f, 150000);
        input.TreasuryMethodId = card;
        var ok = await _db.OperatingExpenses().CreateAsync(actor, input);
        Assert.Equal(150000m, ok.TotalAmount);
    }

    /// <summary>
    /// وارد بقيد يدوي بين إغلاق شفت وفتح التالي يدخل أول المدة،
    /// وقيد يدوي وارد أثناء الشفت يرفع المتاح.
    /// </summary>
    [Fact]
    public async Task Manual_entries_between_and_during_shifts_raise_available()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("45");
        var chart = await _db.SeedAccountingAsync();
        var shifts = _db.TreasuryService();

        var first = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await shifts.CloseShiftAsync(actor, first.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 100000 } });

        // بين الإغلاق والفتح: إيداع يدوي 5,000 على حساب الخزينة.
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            chart["1101"].Id, chart["4100"].Id, 5000);
        await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });

        var ok = await _db.OperatingExpenses().CreateAsync(actor, Paid(f, 105000));
        Assert.Equal(105000m, ok.TotalAmount);

        // أثناء الشفت: إيداع يدوي آخر 1,000 يرفع المتاح من جديد.
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            chart["1101"].Id, chart["4100"].Id, 1000);
        var ok2 = await _db.OperatingExpenses().CreateAsync(actor, Paid(f, 1000));
        Assert.Equal(1000m, ok2.TotalAmount);
    }

    /// <summary>متاح الحارس بلا شفت مفتوح (دالة داخلية تُستدعى بالانعكاس).</summary>
    private async Task<decimal> GuardAvailableAsync(Guid treasuryId, Guid branchId)
    {
        var method = typeof(OperatingExpenseRepository).GetMethod(
            "TreasuryAvailableBalanceAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await using var connection = await _db.Factory.OpenAsync();
        var task = (Task<decimal>)method.Invoke(null,
            new object?[] { connection, null, treasuryId, branchId, null,
                CancellationToken.None })!;
        return await task;
    }

    /// <summary>تقادم مستند 90 يوماً في جدوله (أسماء جداول ثابتة من الاختبار فقط).</summary>
    private async Task Age90DaysAsync(string table, Guid id)
    {
        Assert.Contains(table, new[] { "operating_expenses", "journal_entries", "vouchers" });
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            $"UPDATE {table} SET created_at = now() - interval '90 days' WHERE id = @id",
            new { id });
    }

    /// <summary>
    /// لا حد زمني: مسودة مصروف عمرها 90 يوماً بلا شفت مفتوح تحجز قيمتها
    /// كاملة في فرعها وحده حتى تترحّل، وبعد ترحيلها لا تُخصم ثانية.
    /// </summary>
    [Fact]
    public async Task Old_expense_draft_without_shift_reserves_until_posted()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("46");
        var chart = await _db.SeedAccountingAsync();
        var other = await _db.CreateBranchAsync("EXP-B-46O", "فرع آخر 46");
        await _db.PostBalancedEntryAsync(other, DateTime.Today,
            chart["1101"].Id, chart["4100"].Id, 100000);

        var old = await _db.OperatingExpenses().CreateAsync(actor, Paid(f, 100000));
        await Age90DaysAsync("operating_expenses", old.Id);

        Assert.Equal(0m, await GuardAvailableAsync(f.TreasuryId, f.Branch));
        // عزل الفرع: مسودة فرع لا تحجز متاح فرع آخر على نفس الخزينة.
        Assert.Equal(100000m, await GuardAvailableAsync(f.TreasuryId, other));
        var blocked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, Paid(f, 1)));
        Assert.Equal("validation.expense_treasury_balance", blocked.Code);

        // الترحيل يستهلك الحجز مرة واحدة: المتاح صفر لا سالب (لا خصم مزدوج).
        await _db.OperatingExpenses().PostAsync(actor, old.Id);
        Assert.Equal(0m, await GuardAvailableAsync(f.TreasuryId, f.Branch));
    }

    /// <summary>قيد مسودة عمره 90 يوماً بلا شفت مفتوح يحجز حتى يترحّل، بلا خصم مزدوج.</summary>
    [Fact]
    public async Task Old_journal_draft_without_shift_reserves_until_posted()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("47");
        var chart = await _db.SeedAccountingAsync();

        var draft = await _db.JournalEntryService().CreateAsync(actor, new JournalEntryInput
        {
            JournalId = await _db.JournalIdByCodeAsync("GEN"),
            BranchId = f.Branch, EntryDate = DateTime.Today,
            Description = "قيد مسودة قديم",
            Lines =
            {
                new JournalEntryLineInput { AccountId = chart["5300"].Id, Debit = 70000 },
                new JournalEntryLineInput { AccountId = chart["1101"].Id, Credit = 70000 }
            }
        });
        await Age90DaysAsync("journal_entries", draft.Header.Id);

        Assert.Equal(30000m, await GuardAvailableAsync(f.TreasuryId, f.Branch));
        var blocked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, Paid(f, 30001)));
        Assert.Equal("validation.expense_treasury_balance", blocked.Code);

        await _db.JournalEntryService().PostAsync(actor, draft.Header.Id);
        Assert.Equal(30000m, await GuardAvailableAsync(f.TreasuryId, f.Branch));
    }

    /// <summary>سند صرف مسودة بلا قيد عمره 90 يوماً يحجز حتى يُلغى فيتحرر الحجز.</summary>
    [Fact]
    public async Task Old_voucher_draft_without_journal_reserves_until_cancelled()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("48");

        var voucher = await _db.TreasuryService().CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Payment, BranchId = f.Branch,
            DocDate = DateTime.Today, PartyType = "S", PartyId = f.Supplier.Id,
            PartyName = f.Supplier.NameAr, TreasuryId = f.TreasuryId,
            Lines = { new VoucherLineInput { TreasuryMethodId = f.CashMethod, Amount = 40000 } }
        });
        Assert.Null(voucher.JournalEntryId);
        await Age90DaysAsync("vouchers", voucher.Id);

        Assert.Equal(60000m, await GuardAvailableAsync(f.TreasuryId, f.Branch));
        var blocked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, Paid(f, 60001)));
        Assert.Equal("validation.expense_treasury_balance", blocked.Code);

        await _db.TreasuryService().CancelVoucherAsync(actor, voucher.Id);
        Assert.Equal(100000m, await GuardAvailableAsync(f.TreasuryId, f.Branch));
    }
}
