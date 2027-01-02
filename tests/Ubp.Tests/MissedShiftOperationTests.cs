using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إضافة عملية فائتة داخل شفت مغلق تحت المراجعة (0380): مصروف وسند
/// صرف وسداد مؤجل مربوطة بالشفت بتاريخ يومه وسبب إلزامي، تظهر في
/// تقريره وترحّل مع اعتماد المراجعة، والشفت المعتمد يرفضها.
/// </summary>
public sealed class MissedShiftOperationTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public MissedShiftOperationTests(TestDb db) => _db = db;

    [Fact]
    public async Task Missed_expense_voucher_and_deferred_post_with_review()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("MO-B-1", "فرع عملية فائتة");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "MO-S-1", NameAr = "مورد فائتة" });
        var treasuryId = await _db.CreateTreasuryAsync(actor.UserId, branch,
            "MO-T-1", chart["1101"].Id);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 1000);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.OperatingExpense, chart["5300"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.SupplierPayable, chart["2100"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.SupplierAdvances, chart["2100"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.CashOverShort, chart["5300"].Id);

        // مصروف آجل مرحّل قبل الشفت لسداده فائتاً.
        var deferredDraft = await _db.OperatingExpenses().CreateAsync(actor,
            new OperatingExpenseInput
            {
                BranchId = branch, DocDate = DateTime.Today,
                SupplierId = supplier.Id,
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        Description = "آجل فائت", Quantity = 1, UnitPrice = 300
                    }
                }
            });
        var deferred = await _db.OperatingExpenses().PostAsync(actor, deferredDraft.Id);

        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await shifts.CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>
            {
                new() { TreasuryId = treasuryId, CountedCash = 0 }
            });

        // بلا سبب مرفوضة.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, new OperatingExpenseInput
            {
                BranchId = branch, SupplierId = supplier.Id, TreasuryId = treasuryId,
                MissedShiftId = shift.Id,
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        AccountId = chart["5300"].Id, Quantity = 1, UnitPrice = 100
                    }
                }
            }));

        var expense = await _db.OperatingExpenses().CreateAsync(actor,
            new OperatingExpenseInput
            {
                BranchId = branch, SupplierId = supplier.Id, TreasuryId = treasuryId,
                MissedShiftId = shift.Id, MissedReason = "فات تسجيله",
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        AccountId = chart["5300"].Id, Description = "مصروف فائت",
                        Quantity = 1, UnitPrice = 100
                    }
                }
            });
        Assert.Equal(shift.Id, expense.ShiftId);
        Assert.True(expense.IsDraft);

        var methods = await shifts.ListMethodsAsync(actor, treasuryId);
        var voucher = await shifts.CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Payment, BranchId = branch,
            PartyId = supplier.Id, PartyName = supplier.NameAr,
            TreasuryId = treasuryId, MissedShiftId = shift.Id,
            MissedReason = "فات تسجيله",
            Lines =
            {
                new VoucherLineInput
                {
                    TreasuryMethodId = methods[0].Id, Amount = 50
                }
            }
        });
        Assert.Equal(shift.Id, voucher.ShiftId);
        Assert.True(voucher.IsDraft);

        var payment = await _db.OperatingExpenses().PayDeferredAsync(actor,
            new OperatingExpensePaymentInput
            {
                ExpenseId = deferred.Id, TreasuryId = treasuryId, Amount = 300,
                MissedShiftId = shift.Id, MissedReason = "فات تسجيله"
            });
        Assert.Equal(shift.Id, payment.ShiftId);

        // التقرير بعد الإضافة: المصروف والسداد ظاهران والمتوقع ناقص الكل.
        var report = await shifts.GetShiftReportAsync(actor, shift.Id);
        Assert.Contains(report.Expenses, e => e.Amount == 100);
        Assert.Contains(report.Expenses, e => e.Amount == 300);
        var count = Assert.Single(report.CashCounts,
            c => c.TreasuryId == treasuryId);
        Assert.Equal(-450m, count.ExpectedCash);
        Assert.Equal(450m, count.Variance);

        await shifts.ReviewShiftAsync(actor, shift.Id);

        var postedExpense = await _db.OperatingExpenses().GetAsync(actor, expense.Id);
        Assert.False(postedExpense.IsDraft);
        var postedVoucher = await shifts.GetVoucherAsync(actor, voucher.Id);
        Assert.False(postedVoucher.IsDraft);
        await using var connection = await _db.Factory.OpenAsync();
        var draftEntries = await connection.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM journal_entries
            WHERE shift_id = @shiftId AND status = 'draft'
            """, new { shiftId = shift.Id });
        Assert.Equal(0, draftEntries);

        // بعد الاعتماد الإضافة مرفوضة.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, new OperatingExpenseInput
            {
                BranchId = branch, SupplierId = supplier.Id, TreasuryId = treasuryId,
                MissedShiftId = shift.Id, MissedReason = "متأخر",
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        AccountId = chart["5300"].Id, Quantity = 1, UnitPrice = 10
                    }
                }
            }));
    }
}
