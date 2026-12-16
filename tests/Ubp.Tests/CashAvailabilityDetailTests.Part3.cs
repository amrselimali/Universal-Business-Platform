using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من CashAvailabilityDetailTests — آخر عد نقدي (النقد
/// المعدود) في آخر شفت مقفول تحت آخر المدة، والفرق آخر المدة ناقصه
/// بإشارته، وتفصيل الفرق مستندات ما بعد العد من مكوّنات حارس
/// الخزينة نفسها ومجموعها يقفل عليه، وبلا عدّ سابق شرطة لا صفر.</summary>
public sealed partial class CashAvailabilityDetailTests
{
    private async Task<TreasuryCashAvailability> CheckAsync(
        Ubp.Core.Security.ActorContext actor, Fixture f) =>
        (await _db.TreasuryService().CheckCashAvailabilityAsync(actor))
        .Single(b => b.BranchId == f.Branch)
        .Treasuries.Single(t => t.TreasuryId == f.TreasuryId);

    /// <summary>
    /// داخل شفت مفتوح بُنيت أول مدته على آخر عد: الفرق موجباً هو
    /// حركة ما بين الشفتات وحركة الشفت وقيوده أثناءه ناقص المسودات
    /// الحاجزة، ومستنداته سطراً سطراً تقفل عليه بلا سطر موازنة.
    /// </summary>
    [Fact]
    public async Task Open_shift_counted_difference_details_close_on_it()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("5");
        var cash = f.Chart["1101"].Id;
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            cash, f.Chart["4100"].Id, 1000);
        var shifts = _db.TreasuryService();
        var first = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await DraftExpenseAsync(actor, f, 40);
        await shifts.CloseShiftAsync(actor, first.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 960 } });

        // حركة بعد العد: بين الشفتات ثم داخل الشفت المفتوح.
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            cash, f.Chart["4100"].Id, 500);
        await InsertVoucherAsync(f, "CCD-V-5A", 200);
        await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await InsertVoucherAsync(f, "CCD-V-5B", 300);
        await DraftJournalAsync(actor, f, f.Chart["5300"].Id, cash, 100,
            "قيد مسودة أثناء الشفت بعد العد");
        await DraftExpenseAsync(actor, f, 60);

        var check = await CheckAsync(actor, f);
        Assert.True(check.HasOpenShift);
        Assert.Equal(1800m, check.Available);
        Assert.Equal(960m, check.LastCountedCash);
        Assert.NotNull(check.LastCountedAt);
        Assert.False(string.IsNullOrWhiteSpace(check.LastCountedShiftCode));
        Assert.Equal(840m, check.CountedDifference);

        var counted = await DetailAsync(actor, f,
            CashAvailabilityKeys.LastCounted);
        AssertCloses(counted, 960m);
        var countLine = Assert.Single(counted.Lines);
        Assert.Equal("treasury.cash_check.doc.shift_count",
            countLine.DocumentKey);
        Assert.Equal(check.LastCountedShiftCode, countLine.DocumentNo);
        Assert.NotNull(countLine.Date);

        var difference = await DetailAsync(actor, f,
            CashAvailabilityKeys.CountedDifference);
        AssertCloses(difference, 840m);
        Assert.Equal(5, difference.Lines.Count);
        Assert.All(difference.Lines, l => Assert.NotNull(l.Date));
        Assert.Contains(difference.Lines, l => l.DocumentNo == "CCD-V-5A");
        Assert.Contains(difference.Lines, l => l.DocumentNo == "CCD-V-5B");
        Assert.Contains(difference.Lines, l => l.Amount == -60m);
    }

    /// <summary>
    /// بلا شفت مفتوح: الفرق سالباً، وتفصيله مستندات مكوّنات الحارس
    /// المسجلة بعد إغلاق شفت العد زائد سطر صريح لما قبل العد يقفل
    /// المجموع عليه، وسطر ما قبل العد يُضغط لمستنداته فتقفل عليه.
    /// </summary>
    [Fact]
    public async Task No_shift_counted_difference_details_close_on_it()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("6");
        var cash = f.Chart["1101"].Id;
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            cash, f.Chart["4100"].Id, 1000);
        var shifts = _db.TreasuryService();
        var first = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await DraftExpenseAsync(actor, f, 40);
        await shifts.CloseShiftAsync(actor, first.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 900 } });

        // حركة بعد العد بلا شفت مفتوح، من مكوّنات الحارس الأربعة.
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            f.Chart["4100"].Id, cash, 500);
        await DraftJournalAsync(actor, f, cash, f.Chart["5300"].Id, 120,
            "قيد مسودة بعد العد");
        await InsertVoucherAsync(f, "CCD-V-6", 200, "draft");
        await DraftExpenseAsync(actor, f, 60);

        var check = await CheckAsync(actor, f);
        Assert.False(check.HasOpenShift);
        Assert.Equal(720m, check.Available);
        Assert.Equal(900m, check.LastCountedCash);
        Assert.NotNull(check.LastCountedAt);
        Assert.Equal(-180m, check.CountedDifference);

        var difference = await DetailAsync(actor, f,
            CashAvailabilityKeys.CountedDifference);
        AssertCloses(difference, -180m);
        Assert.Equal(5, difference.Lines.Count);
        Assert.All(difference.Lines, l => Assert.NotNull(l.Date));
        // سطر ما قبل العد صريح أولاً: (1000 مرحّل − 40 مسودة) − 900 عدّ.
        var residual = difference.Lines[0];
        Assert.Equal(CashAvailabilityKeys.CountedDifferenceResidual,
            residual.DrillKey);
        Assert.Equal(60m, residual.Amount);
        Assert.Equal(check.LastCountedShiftCode, residual.DocumentNo);
        Assert.Equal(-240m, difference.Lines.Skip(1).Sum(l => l.Amount));
        Assert.Contains(difference.Lines, l => l.DocumentNo == "CCD-V-6");

        var residualDetail = await DetailAsync(actor, f,
            CashAvailabilityKeys.CountedDifferenceResidual);
        AssertCloses(residualDetail, 60m);
        Assert.Equal(3, residualDetail.Lines.Count);
        Assert.Contains(residualDetail.Lines, l =>
            l.Amount == -900m
            && l.DocumentKey == "treasury.cash_check.doc.shift_count");
    }

    /// <summary>
    /// بلا عدّ سابق — بلا شفت وداخل شفت مفتوح — آخر عد والفرق
    /// غائبان (شرطة في العرض) لا صفر مخترع، ولا تفصيل لهما.
    /// </summary>
    [Fact]
    public async Task No_previous_count_shows_dash_not_invented_zero()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("7");
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            f.Chart["1101"].Id, f.Chart["4100"].Id, 1000);

        var check = await CheckAsync(actor, f);
        Assert.Equal(1000m, check.Available);
        Assert.Null(check.LastCountedCash);
        Assert.Null(check.LastCountedAt);
        Assert.Null(check.CountedDifference);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            DetailAsync(actor, f, CashAvailabilityKeys.LastCounted));
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            DetailAsync(actor, f, CashAvailabilityKeys.CountedDifference));

        await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        check = await CheckAsync(actor, f);
        Assert.True(check.HasOpenShift);
        Assert.Null(check.LastCountedCash);
        Assert.Null(check.CountedDifference);
    }

    /// <summary>
    /// أرقام صورة صاحب المشروع: آخر عد نقدي 495 وفرقا عدّ ‎+20‎
    /// و‎-365‎ رُحّلا بين الإغلاق والفتح التالي. العجز متشال من
    /// المعدود أصلاً، فأول المدة تساوي المعدود نفسه لا 150، والفرق
    /// صفر، وقيد فرق عدّ أثناء الشفت المفتوح لا يخصم ثانية.
    /// </summary>
    [Fact]
    public async Task Count_variance_journals_do_not_deduct_twice_from_counted()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("8");
        var cash = f.Chart["1101"].Id;
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            cash, f.Chart["4100"].Id, 860);
        var shifts = _db.TreasuryService();
        var first = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await shifts.CloseShiftAsync(actor, first.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 495 } });

        // قيدا فرق العد عند اعتماد المراجعة، بين الإغلاق والفتح.
        await VarianceJournalAsync(f, cash, f.Chart["4100"].Id, 20);
        await VarianceJournalAsync(f, f.Chart["5300"].Id, cash, 365);
        await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });

        var check = await CheckAsync(actor, f);
        Assert.Equal(495m, check.Opening);
        Assert.Equal(495m, check.Available);
        Assert.Equal(495m, check.LastCountedCash);
        Assert.Equal(0m, check.CountedDifference);
        var between = await DetailAsync(actor, f,
            "treasury.cash_check.opening_between");
        AssertCloses(between, 0m);
        Assert.Empty(between.Lines);
        AssertCloses(await DetailAsync(actor, f,
            CashAvailabilityKeys.CountedDifference), 0m);

        // اعتماد مراجعة شفت سابق أثناء الشفت المفتوح: لا خصم ثانٍ.
        await VarianceJournalAsync(f, f.Chart["5300"].Id, cash, 50);
        check = await CheckAsync(actor, f);
        Assert.Equal(495m, check.Available);
        AssertCloses(await DetailAsync(actor, f,
            "treasury.cash_check.journal_movement"), 0m);
    }

    /// <summary>قيد فرق عدّ مرحّل بمصدر cash_shift كما ينشئه اعتماد المراجعة.</summary>
    private async Task VarianceJournalAsync(Fixture f, Guid debitAccount,
        Guid creditAccount, decimal amount)
    {
        var actor = await _db.AdminActorAsync();
        var detail = await _db.JournalEntryService().CreateAsync(actor,
            new JournalEntryInput
            {
                JournalId = await _db.JournalIdByCodeAsync("GEN"),
                BranchId = f.Branch, EntryDate = DateTime.Today,
                Description = "فرق عد شفت",
                Lines =
                {
                    new JournalEntryLineInput
                    { AccountId = debitAccount, Debit = amount },
                    new JournalEntryLineInput
                    { AccountId = creditAccount, Credit = amount }
                }
            });
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(
            "UPDATE journal_entries SET source_type = 'cash_shift' WHERE id = @id",
            new { id = detail.Header.Id });
        await _db.JournalEntryService().PostAsync(actor, detail.Header.Id);
    }
}
