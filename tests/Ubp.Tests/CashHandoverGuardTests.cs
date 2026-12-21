using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حارس النقدية المتاحة على تسليم النقدية: إنشاء وتعديل مبلغ أو عمولة من
/// تعديل بيانات الشفت بالمبلغ والعمولة معاً، مع استبعاد قيمة التسليم
/// الحالي عند تعديله حتى لا يحجز نفسه.
/// </summary>
public sealed class CashHandoverGuardTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public CashHandoverGuardTests(TestDb db) => _db = db;

    [Fact]
    public async Task Handover_create_and_edit_respect_available_cash()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.CashClearing,
            chart["1101"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.CashHandoverCommission, chart["5300"].Id);
        var branch = await _db.CreateBranchAsync("CHG-B-1", "فرع حارس التسليم");
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "CHG-T-1", NameAr = "خزينة حارس التسليم",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            FollowInShift = true
        }, actor.UserId);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 1000);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor, new ShiftInput
        { NormalShift = true, BranchId = branch });

        // داخل المتاح: 600 من 1000.
        var handoverId = await _db.TreasuryService().CreateCashHandoverAsync(actor,
            new CashHandoverInput
            {
                BranchId = branch, TreasuryId = treasuryId, Amount = 600,
                DocDate = DateTime.Today
            });

        // خارج المتاح بالمبلغ والعمولة معاً: 450 + 0 فوق الباقي 400.
        var createError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.TreasuryService().CreateCashHandoverAsync(actor, new CashHandoverInput
            {
                BranchId = branch, TreasuryId = treasuryId, Amount = 450,
                DocDate = DateTime.Today
            }));
        Assert.Equal("validation.expense_treasury_balance", createError.Code);

        // تعديل المبلغ إلى 900 يمر رغم أن المتاح الظاهر 400، لأن قيمة
        // التسليم الحالي 600 مستبعدة من الحجز.
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = shift.Id, EntityType = "cash_handover", DocId = handoverId,
            Field = "amount", NewValue = "900"
        });

        // تعديل المبلغ فوق المتاح الكلي 1000 يرفض بنفس الرسالة.
        var editError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
            {
                ShiftId = shift.Id, EntityType = "cash_handover", DocId = handoverId,
                Field = "amount", NewValue = "1100"
            }));
        Assert.Equal("validation.expense_treasury_balance", editError.Code);

        // تعديل العمولة داخل المتاح: 900 + 50، ثم فوقه: 900 + 200.
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = shift.Id, EntityType = "cash_handover", DocId = handoverId,
            Field = "commission", NewValue = "50"
        });
        var commissionError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
            {
                ShiftId = shift.Id, EntityType = "cash_handover", DocId = handoverId,
                Field = "commission", NewValue = "200"
            }));
        Assert.Equal("validation.expense_treasury_balance", commissionError.Code);
    }
}
