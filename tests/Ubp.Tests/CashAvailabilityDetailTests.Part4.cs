using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حالة مدينة نصر: مصروف مسودة في شفت مقفول يُعتمد أثناء شفت مفتوح،
/// فلا يتغير متاح الشفت الحالي — سند صرف المصروف يُنشأ بتوقيت
/// الاعتماد ومربوط بالشفت السابق، والنقد خرج واتعدّ فيه أصلاً،
/// فخصمه من حركة الشفت المفتوح خصم مزدوج. وحركات الشفت الحالي
/// نفسه تفضل محسوبة في الحارس وفحص النقدية وتفصيله.
/// </summary>
public sealed partial class CashAvailabilityDetailTests
{
    [Fact]
    public async Task Approving_previous_shift_expenses_does_not_reduce_open_shift_available()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("9");
        var treasury = _db.TreasuryService();

        // الشفت السابق: تحصيل 10,890 ومصروف مسودة 3,830،
        // وأُقفل بعدّ 7,060 — النقد الباقي بعد خروج المصروف.
        var previous = await treasury.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await InsertVoucherAsync(f, "CCD-V-9A", 10890);
        await DraftExpenseAsync(actor, f, 3830);
        await treasury.CloseShiftAsync(actor, previous.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 7060 } });

        // الشفت الحالي مفتوح: المتاح أول المدة المعدودة كاملة.
        await treasury.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        var before = (await treasury.CheckCashAvailabilityAsync(actor))
            .Single(b => b.BranchId == f.Branch).Treasuries
            .Single(t => t.TreasuryId == f.TreasuryId);
        Assert.True(before.HasOpenShift);
        Assert.Equal(7060m, before.Available);

        // اعتماد مراجعة الشفت السابق يرحّل مصروفه وينشئ سند صرفه
        // الآن، أثناء الشفت الحالي — المتاح لا يتغير.
        await treasury.ReviewShiftAsync(actor, previous.Id);
        var after = (await treasury.CheckCashAvailabilityAsync(actor))
            .Single(b => b.BranchId == f.Branch).Treasuries
            .Single(t => t.TreasuryId == f.TreasuryId);
        Assert.Equal(7060m, after.Available);
        Assert.Equal(0m, after.Lines
            .Single(l => l.LabelKey == "treasury.cash_check.shift_movement")
            .Amount);
        var movement = await DetailAsync(actor, f,
            "treasury.cash_check.shift_movement");
        AssertCloses(movement, 0m);
        Assert.Empty(movement.Lines);

        // حركة الشفت الحالي نفسه تفضل محسوبة: تحصيل 100 يرفع المتاح.
        await InsertVoucherAsync(f, "CCD-V-9B", 100);
        var current = (await treasury.CheckCashAvailabilityAsync(actor))
            .Single(b => b.BranchId == f.Branch).Treasuries
            .Single(t => t.TreasuryId == f.TreasuryId);
        Assert.Equal(7160m, current.Available);
        var currentMovement = await DetailAsync(actor, f,
            "treasury.cash_check.shift_movement");
        AssertCloses(currentMovement, 100m);
        Assert.Equal("CCD-V-9B",
            Assert.Single(currentMovement.Lines).DocumentNo);
    }
}
