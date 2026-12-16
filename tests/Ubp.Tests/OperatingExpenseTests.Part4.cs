using Dapper;
using Npgsql;
using Ubp.Core.Models;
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

    /// <summary>مسودة منسية قديمة بلا شفت مفتوح لا تخنق الرصيد للأبد.</summary>
    [Fact]
    public async Task Forgotten_old_draft_without_shift_does_not_block_forever()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("46");

        var old = await _db.OperatingExpenses().CreateAsync(actor, Paid(f, 100000));
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            "UPDATE operating_expenses SET created_at = now() - interval '31 days' " +
            "WHERE id = @id", new { id = old.Id });

        var ok = await _db.OperatingExpenses().CreateAsync(actor, Paid(f, 100000));
        Assert.Equal(100000m, ok.TotalAmount);
    }
}
